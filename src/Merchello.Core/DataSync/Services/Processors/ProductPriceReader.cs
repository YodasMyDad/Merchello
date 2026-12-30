using System.Globalization;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Works out what the price columns of a row change.
/// <para>
/// "Variant Price" and "Variant Compare At Price" are the prices in force, in our exports of every release and in
/// Shopify files: the sale price and the regular price during a sale, and only the regular price before and after a
/// timed sale. "Sale Price", "Sale Start (UTC)" and "Sale End (UTC)" describe a timed sale at any moment.
/// </para>
/// </summary>
internal static class ProductPriceReader
{
    // Releases without the sale columns write prices with two decimals
    private const int ExportedDecimals = 2;

    /// <param name="toShop">Adds or takes off tax, or null when the file has the same kind of prices as the shop.</param>
    /// <param name="round">Rounds to the currency of the shop.</param>
    /// <returns>The new price, or null when it stays as it is.</returns>
    public static ProductPrice? Read(
        DataSyncRowChanges changes,
        ProductPrice current,
        DateTime utcNow,
        Func<decimal, decimal>? toShop,
        Func<decimal, decimal> round,
        out ProductImportProblem? problem)
    {
        problem = null;
        var row = changes.Row;
        var describesSale = row.GetDecimal("SalePrice").HasValue;
        var updated = describesSale
            ? ReadDescribedSale(changes, current, utcNow, toShop, round, ref problem)
            : ReadPricesInForce(changes, current, utcNow, toShop, round, ref problem);
        if (describesSale && updated.Sale == null)
        {
            return updated == current ? null : updated;
        }

        // Untimed sales are exported without these columns, so a blank cell only clears a timed one
        var salePrice = describesSale ? default : changes.Number("SalePrice", current.IsTimed ? current.Sale : null, ExportedDecimals, toShop);
        var start = changes.Date("SaleStartUtc", current.SaleStartUtc);
        var end = changes.Date("SaleEndUtc", current.SaleEndUtc);
        if (salePrice.IsClear)
        {
            updated = new ProductPrice(updated.Regular);
        }
        else if (start.IsChange || end.IsChange)
        {
            if (updated.Sale == null)
            {
                problem ??= new ProductImportProblem("sale_dates_without_price",
                    "The row has sale dates but no sale price, so the dates were not saved.", row.RowNumber, "SalePrice");
            }
            else
            {
                updated = updated with { SaleStartUtc = start.Or(updated.SaleStartUtc), SaleEndUtc = end.Or(updated.SaleEndUtc) };
            }
        }

        if (updated.Sale >= updated.Regular)
        {
            problem = NotLower(updated.Sale.Value, updated.Regular, row.RowNumber);
            return null;
        }

        if (updated.SaleStartUtc >= updated.SaleEndUtc)
        {
            problem = new ProductImportProblem("sale_dates_reversed",
                $"The sale would end ({ProductExportCells.Date(updated.SaleEndUtc)}) before it starts ({ProductExportCells.Date(updated.SaleStartUtc)}), so the price and the dates were not changed.",
                row.RowNumber, "SaleEndUtc");
            return null;
        }

        return updated == current ? null : updated;
    }

    /// <summary>
    /// Reads a row with a sale price. Then two cells can have the price of the sale, and the result only depends on the row:
    /// if it depended on which cell differs from the shop, a second import of the file would take the other one.
    /// </summary>
    private static ProductPrice ReadDescribedSale(
        DataSyncRowChanges changes,
        ProductPrice current,
        DateTime utcNow,
        Func<decimal, decimal>? toShop,
        Func<decimal, decimal> round,
        ref ProductImportProblem? problem)
    {
        var row = changes.Row;
        var price = row.GetDecimal("VariantPrice");
        var compareAt = row.GetDecimal("VariantCompareAtPrice");
        var salePrice = row.GetDecimal("SalePrice")!.Value;
        var isInForce = !(current.SaleEndUtc <= utcNow) && !(current.SaleStartUtc > utcNow);
        if (compareAt.HasValue && compareAt <= (price ?? 0m))
        {
            if (current.Sale == null)
            {
                problem = new ProductImportProblem("sale_price_unclear",
                    "\"Variant Compare At Price\" says that there is no sale, so \"Sale Price\" was not used. Clear \"Variant Compare At Price\" to add the sale.",
                    row.RowNumber, "SalePrice");
            }

            return new ProductPrice(price.HasValue ? Convert(price.Value, current.Regular) : isInForce ? current.Sale ?? current.Regular : current.Regular);
        }

        // Exported while the sale was running, so the price in force is the price of the sale
        if (compareAt.HasValue)
        {
            if (price.HasValue && price != salePrice)
            {
                problem = new ProductImportProblem("sale_price_unclear",
                    $"\"Variant Price\" is {Text(price.Value)} and \"Sale Price\" is {Text(salePrice)}, but both are the price of the running sale. \"Variant Price\" was used.",
                    row.RowNumber, "SalePrice");
            }

            return current with { Regular = Convert(compareAt.Value, current.Regular), Sale = Convert(price ?? salePrice, current.Sale) };
        }

        if (price.HasValue && price != salePrice)
        {
            return current with { Regular = Convert(price.Value, current.Regular), Sale = Convert(salePrice, current.Sale) };
        }

        return current.Sale is { } sale && (isInForce || (price.HasValue && Convert(price.Value, sale) == sale)) &&
               changes.TryClearBlank("VariantCompareAtPrice", Text(current.Regular))
            ? new ProductPrice(price.HasValue ? Convert(price.Value, sale) : sale)
            : current with { Sale = Convert(salePrice, current.Sale) };

        decimal Convert(decimal cell, decimal? stored) => ConvertPrice(cell, stored, toShop, round);
    }

    private static ProductPrice ReadPricesInForce(
        DataSyncRowChanges changes,
        ProductPrice current,
        DateTime utcNow,
        Func<decimal, decimal>? toShop,
        Func<decimal, decimal> round,
        ref ProductImportProblem? problem)
    {
        var row = changes.Row;
        var price = row.GetDecimal("VariantPrice");
        var compareAt = row.GetDecimal("VariantCompareAtPrice");
        if (price == null && row.Get("VariantPrice") != null)
        {
            return current;
        }

        // Shops write 0 or the price itself when there is no compare-at price
        var saysNoSale = compareAt.HasValue && compareAt.Value <= (price ?? 0m);
        compareAt = saysNoSale ? null : compareAt;

        if (compareAt.HasValue)
        {
            var isUnchanged = current.Sale.HasValue && Same(compareAt.Value, current.Regular) && (price == null || Same(price.Value, current.Sale.Value));
            if (isUnchanged)
            {
                return current;
            }

            var sale = price.HasValue ? Convert(price.Value, current.Sale) : current.Sale ?? current.Regular;
            var regular = Convert(compareAt.Value, current.Regular);
            return regular > sale
                ? HasEnded() ? new ProductPrice(regular, sale) : current with { Regular = regular, Sale = sale }
                : new ProductPrice(sale);
        }

        if (current.Sale is not { } currentSale)
        {
            return price.HasValue ? new ProductPrice(Convert(price.Value, current.Regular)) : current;
        }

        // A timed sale is exported like this before it starts and after it ended
        if (current.IsTimed && (price == null || Same(price.Value, current.Regular)))
        {
            return current;
        }

        // Before and after the sale, only its own price in the row means that the file was made while the sale ran
        var endsSale = saysNoSale ||
                       ((IsInForce() || (price != null && Same(price.Value, currentSale))) && changes.TryClearBlank("VariantCompareAtPrice", Text(current.Regular)));
        if (IsInForce())
        {
            if (endsSale)
            {
                return new ProductPrice(price.HasValue ? Convert(price.Value, currentSale) : currentSale);
            }

            if (price == null || Same(price.Value, currentSale))
            {
                return current;
            }

            var sale = Convert(price.Value, null);
            if (sale < current.Regular)
            {
                return current with { Sale = sale };
            }

            problem = NotLower(sale, current.Regular, row.RowNumber);
            return current;
        }

        // Exported while the sale was running, without the compare-at price
        if (price == null || (!endsSale && Same(price.Value, currentSale)))
        {
            return current;
        }

        var newRegular = Convert(price.Value, null);
        if (newRegular > currentSale)
        {
            return current with { Regular = newRegular };
        }

        if (HasEnded() || endsSale)
        {
            return new ProductPrice(newRegular);
        }

        problem = NotLower(currentSale, newRegular, row.RowNumber);
        return current;

        bool HasEnded() => current.SaleEndUtc <= utcNow;
        bool IsInForce() => !HasEnded() && !(current.SaleStartUtc > utcNow);

        bool Same(decimal cell, decimal stored) => IsSamePrice(cell, stored, toShop, round);
        decimal Convert(decimal cell, decimal? stored) => ConvertPrice(cell, stored, toShop, round);
    }

    private static bool IsSamePrice(decimal cell, decimal stored, Func<decimal, decimal>? toShop, Func<decimal, decimal> round) => toShop == null
        ? DataSyncCellComparer.SameNumber(cell, stored, ExportedDecimals)
        : DataSyncCellComparer.SameNumber(toShop(cell), stored) || toShop(cell) == round(stored);

    /// <summary>
    /// Keeps the exact stored price when the file only has a rounded copy of it.
    /// </summary>
    private static decimal ConvertPrice(decimal cell, decimal? stored, Func<decimal, decimal>? toShop, Func<decimal, decimal> round) =>
        stored.HasValue && IsSamePrice(cell, stored.Value, toShop, round) ? stored.Value : round(toShop?.Invoke(cell) ?? cell);

    private static ProductImportProblem NotLower(decimal sale, decimal regular, int rowNumber) =>
        new("sale_price_not_lower",
            $"The sale price {Text(sale)} is not lower than the regular price {Text(regular)}, so the price was not changed. " +
            "Fill in \"Variant Compare At Price\" with the new regular price, or with 0 to end the sale.",
            rowNumber, "VariantPrice");

    private static string Text(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);
}
