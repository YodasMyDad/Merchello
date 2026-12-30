using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The amounts of an order in a file. Few files say whether the prices include tax and none says whether the delivery is
/// taxed, but the totals tell.
/// </summary>
internal sealed record OrderAmounts
{
    public required decimal LineTotal { get; init; }
    public required decimal Discount { get; init; }
    public required decimal Subtotal { get; init; }
    public required decimal Shipping { get; init; }
    public required decimal Taxes { get; init; }
    public required decimal Duties { get; init; }
    public required decimal Total { get; init; }
    public required bool PricesIncludeTax { get; init; }
    public required bool ShippingIncludesTax { get; init; }

    /// <summary>The value of the taxable lines, and how many there are.</summary>
    private decimal TaxableLineTotal { get; init; }
    private int TaxableLineCount { get; init; }

    /// <param name="mode">What staff chose for the whole file.</param>
    public static OrderAmounts Read(IReadOnlyList<DataSyncMappedRow> rows, DataSyncTaxPriceMode mode)
    {
        var primary = rows[0];
        var lines = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Get("LineitemName")))
            .Select(r => (
                Value: (r.GetDecimal("LineitemPrice") ?? 0m) * Math.Max(1, r.GetInt("LineitemQuantity") ?? 1),
                IsTaxable: r.GetBool("LineitemTaxable") != false))
            .ToList();
        var lineTotal = lines.Sum(l => l.Value);
        var discount = Amount("DiscountAmount");
        var shipping = Amount("Shipping");
        var taxes = Amount("Taxes");
        var duties = Amount("Duties");
        var subtotal = primary.GetDecimal("Subtotal") ?? Math.Max(0m, lineTotal - discount);
        var total = primary.GetDecimal("Total");

        // Some systems write the subtotal before the discount, so the lines have a say as well
        decimal[] subtotals = lines.Count > 0 ? [subtotal, lineTotal - discount] : [subtotal];
        var includesTax = mode switch
        {
            DataSyncTaxPriceMode.GrossIncludingTax => true,
            DataSyncTaxPriceMode.NetExcludingTax => false,
            _ => primary.GetBool("TaxesIncluded") ?? (taxes > 0m && total.HasValue && Difference(0m) < Difference(taxes))
        };
        return new OrderAmounts
        {
            LineTotal = lineTotal,
            Discount = discount,
            Subtotal = subtotal,
            Shipping = shipping,
            Taxes = taxes,
            Duties = duties,
            Total = total ?? (subtotal + shipping + duties + (includesTax ? 0m : taxes)),
            PricesIncludeTax = includesTax,
            ShippingIncludesTax = mode == DataSyncTaxPriceMode.AutoDetect
                ? primary.GetBool("ShippingTaxesIncluded") ?? includesTax
                : includesTax,
            TaxableLineTotal = lines.Where(l => l.IsTaxable).Sum(l => l.Value),
            TaxableLineCount = lines.Count(l => l.IsTaxable)
        };

        decimal Amount(string field) => Math.Max(0m, primary.GetDecimal(field) ?? 0m);

        decimal Difference(decimal taxOnTop) => subtotals.Min(s => Math.Abs(total!.Value - (s + shipping + duties + taxOnTop)));
    }

    /// <summary>
    /// The tax rate of the taxable lines and of the delivery.
    /// </summary>
    /// <param name="knownRates">The rates the store knows. A rate among them is the most likely one.</param>
    /// <param name="smallestUnit">The smallest amount of the order's currency.</param>
    public (decimal Lines, decimal Shipping) GetTaxRates(IReadOnlyCollection<decimal> knownRates, decimal smallestUnit)
    {
        var goods = LineTotal > 0m ? Math.Max(0m, LineTotal - Discount) * (TaxableLineTotal / LineTotal) : 0m;
        if (goods <= 0m || Taxes <= 0m)
        {
            return (0m, 0m);
        }

        // Every line and the delivery can be off by half a unit
        var roundingError = smallestUnit * (TaxableLineCount + 1) / 2m;
        if (Shipping <= 0m)
        {
            return (FindRate(goods, Taxes, PricesIncludeTax).Rate, 0m);
        }

        if (PricesIncludeTax != ShippingIncludesTax)
        {
            // Only one of the two has its tax on top, so the total tells how much tax that is
            var onTop = Math.Clamp(Total - (LineTotal - Discount) - Shipping - Duties, 0m, Taxes);
            var goodsTax = PricesIncludeTax ? Taxes - onTop : onTop;
            return (FindRate(goods, goodsTax, PricesIncludeTax).Rate, FindRate(Shipping, Taxes - goodsTax, ShippingIncludesTax).Rate);
        }

        var untaxedDelivery = FindRate(goods, Taxes, PricesIncludeTax);
        var taxedDelivery = FindRate(goods + Shipping, Taxes, PricesIncludeTax);
        var isDeliveryTaxed = taxedDelivery.Doubt != untaxedDelivery.Doubt
            ? taxedDelivery.Doubt < untaxedDelivery.Doubt
            // Where prices include tax, delivery is taxed as a rule
            : PricesIncludeTax || taxedDelivery.Doubt < Unlikely;
        return isDeliveryTaxed ? (taxedDelivery.Rate, taxedDelivery.Rate) : (untaxedDelivery.Rate, 0m);

        (decimal Rate, int Doubt) FindRate(decimal amount, decimal tax, bool includesTax)
        {
            var net = includesTax ? amount - tax : amount;
            if (net <= 0m)
            {
                return (0m, Unlikely);
            }

            var rate = tax / net * 100m;
            var tolerance = roundingError / net * 100m;
            var known = knownRates.Where(IsClose).OrderBy(r => Math.Abs(r - rate)).ToList();
            if (known.Count > 0)
            {
                return (known[0], 0);
            }

            // Few tax rates have more than one decimal
            for (var decimals = 0; decimals < 2; decimals++)
            {
                var rounded = Math.Round(rate, decimals, MidpointRounding.AwayFromZero);
                if (rounded > 0m && IsClose(rounded))
                {
                    return (rounded, decimals + 1);
                }
            }

            return (Math.Round(rate, 2, MidpointRounding.AwayFromZero), Unlikely);

            bool IsClose(decimal candidate) => candidate > 0m && Math.Abs(candidate - rate) <= tolerance;
        }
    }

    private const int Unlikely = 3;
}
