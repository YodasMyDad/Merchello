using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The lines of an order for what price adjusters add or take off, such as a handling charge. The basket is calculated with
/// the same lines, so it costs the same.
/// </summary>
internal static class PriceAdjustmentLines
{
    private const string AliasKey = "PriceAdjusterAlias";

    /// <summary>
    /// Creates a discount line for each credit and a line of its own for each charge.
    /// </summary>
    /// <param name="adjustments">The adjustments, in store currency.</param>
    /// <param name="taxRate">The rate of a taxed charge, from <see cref="GetTaxRate"/>.</param>
    /// <param name="orderId">The order the lines are for.</param>
    /// <param name="factory">Creates the discount lines.</param>
    /// <param name="convert">Converts to the currency of the lines.</param>
    /// <param name="ids">The id for the line of each adjustment, when lines in two currencies must have the same.</param>
    public static List<LineItem> Create(
        IReadOnlyList<PriceAdjustment> adjustments,
        decimal taxRate,
        Guid orderId,
        LineItemFactory factory,
        Func<decimal, decimal> convert,
        IReadOnlyList<Guid>? ids = null)
    {
        List<LineItem> lines = [];
        for (var i = 0; i < adjustments.Count; i++)
        {
            var adjustment = adjustments[i];
            var amount = convert(Math.Abs(adjustment.Amount));
            if (amount <= 0m)
            {
                continue;
            }

            var sku = $"ADJ-{adjustment.AdjusterAlias.ToUpperInvariant()}";
            if (adjustment.Amount < 0m)
            {
                var data = new Dictionary<string, object> { [AliasKey] = adjustment.AdjusterAlias };
                if (!adjustment.IsTaxable)
                {
                    data[Constants.ExtendedDataKeys.IsNonTaxReducingDiscount] = true;
                }

                Add(factory.CreateDiscountLineItem(name: adjustment.Name, sku: sku, amount: -amount, orderId: orderId, extendedData: data));
                continue;
            }

            var isTaxable = adjustment.IsTaxable && taxRate > 0m;
            var charge = LineItemFactory.CreateCustomLineItem(
                orderId, adjustment.Name, sku, amount, 0m, 1, isTaxable, isTaxable ? taxRate : 0m);
            charge.ExtendedData[AliasKey] = adjustment.AdjusterAlias;
            Add(charge);

            void Add(LineItem line)
            {
                line.Id = ids?[i] ?? line.Id;
                lines.Add(line);
            }
        }

        return lines;
    }

    /// <summary>
    /// Whether a price adjuster made this line.
    /// </summary>
    public static bool IsPriceAdjustment(this LineItem lineItem) => lineItem.ExtendedData.ContainsKey(AliasKey);

    /// <summary>
    /// Whether this is what a price adjuster charges. Discounts are given on the goods, so such a line only takes the part
    /// of an order discount that is more than the goods cost.
    /// </summary>
    public static bool IsPriceAdjustmentCharge(this LineItem lineItem) =>
        lineItem.LineItemType == LineItemType.Custom && lineItem.IsPriceAdjustment();

    /// <summary>
    /// The tax rate of a taxed charge: the average of the goods.
    /// </summary>
    /// <param name="lineItems">The other lines.</param>
    /// <param name="pricesIncludeTax">Whether the basket or invoice counts as tax inclusive.</param>
    /// <param name="isTaxExempt">Whether the buyer pays no tax.</param>
    public static decimal GetTaxRate(IReadOnlyCollection<LineItem> lineItems, bool pricesIncludeTax, bool isTaxExempt)
    {
        if (isTaxExempt)
        {
            return 0m;
        }

        var amounts = lineItems
            .Where(LineItemTaxBasisExtensions.IsPricedLine)
            .Select(li => (
                Amount: Math.Max(0m, li.ToContainerAmount(li.Amount * li.Quantity, pricesIncludeTax)),
                TaxRate: li.IsTaxable ? Math.Max(0m, li.TaxRate) : 0m))
            .ToList();
        var total = amounts.Sum(x => x.Amount);
        return total > 0m
            ? Math.Round(amounts.Sum(x => x.Amount * x.TaxRate) / total, 4, MidpointRounding.AwayFromZero)
            : 0m;
    }
}
