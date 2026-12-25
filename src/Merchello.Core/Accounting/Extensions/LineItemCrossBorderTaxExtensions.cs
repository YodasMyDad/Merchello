using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Services;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Cross-border dynamic VAT on a line. The line keeps the price it was sold at, with the tax of the home country in it,
/// and records that country's rate. The totals hold the tax of the destination instead, and so must every place that
/// shows the line. A line without a record is charged as it is priced.
/// </summary>
internal static class LineItemCrossBorderTaxExtensions
{
    /// <summary>
    /// Records which lines have their home tax replaced. Call this where the totals of a basket or invoice are set, after
    /// the lines have their final tax rates.
    /// </summary>
    /// <param name="lineItems">All lines.</param>
    /// <param name="isEnabled">Cross-border dynamic VAT is on and the buyer pays tax.</param>
    /// <param name="containerPricesIncludeTax"><c>PricesIncludeTax</c> of the basket or invoice.</param>
    /// <param name="homeTaxRatesByGroup">The home country's rate of each tax group.</param>
    public static void RecordReplacedHomeTaxRates(
        this IEnumerable<LineItem> lineItems,
        bool isEnabled,
        bool containerPricesIncludeTax,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup)
    {
        foreach (var line in lineItems)
        {
            if (isEnabled &&
                line.IsTaxable &&
                LineItemTaxBasisExtensions.IsPricedLine(line) &&
                line.GetPricesIncludeTax(containerPricesIncludeTax) &&
                line.TaxGroupId is { } taxGroupId &&
                homeTaxRatesByGroup != null &&
                homeTaxRatesByGroup.TryGetValue(taxGroupId, out var homeTaxRate) &&
                CrossBorderTax.Applies(homeTaxRate, line.TaxRate))
            {
                line.ExtendedData[Constants.ExtendedDataKeys.ReplacedHomeTaxRate] = homeTaxRate;
            }
            else
            {
                line.ExtendedData.Remove(Constants.ExtendedDataKeys.ReplacedHomeTaxRate);
            }
        }
    }

    /// <summary>Gives a copy of a line the record of the original.</summary>
    public static void CopyReplacedHomeTaxRateFrom(this LineItem line, LineItem original)
    {
        if (original.GetReplacedHomeTaxRate() is { } homeTaxRate)
        {
            line.ExtendedData[Constants.ExtendedDataKeys.ReplacedHomeTaxRate] = homeTaxRate;
        }
    }

    /// <summary>
    /// Returns the home tax rate inside the line's price when the totals hold the destination's tax instead, or null.
    /// </summary>
    public static decimal? GetReplacedHomeTaxRate(this LineItem line) => ReadReplacedHomeTaxRate(line.ExtendedData);

    public static decimal? ReadReplacedHomeTaxRate(IReadOnlyDictionary<string, object>? extendedData) =>
        extendedData != null &&
        extendedData.TryGetValue(Constants.ExtendedDataKeys.ReplacedHomeTaxRate, out var raw) &&
        decimal.TryParse(
            Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var rate)
            ? rate
            : null;

    /// <summary>
    /// What the line's price is multiplied by to hold the tax it is charged with. 1 when nothing is replaced.
    /// </summary>
    public static decimal GetDestinationTaxFactor(this LineItem line) =>
        GetDestinationTaxFactor(line.ExtendedData, line.TaxRate);

    public static decimal GetDestinationTaxFactor(IReadOnlyDictionary<string, object>? extendedData, decimal taxRate) =>
        ReadReplacedHomeTaxRate(extendedData) is { } homeTaxRate
            ? (1m + (Math.Max(0m, taxRate) / 100m)) / (1m + (homeTaxRate / 100m))
            : 1m;

    /// <summary>
    /// The factor for an amount that belongs to all lines together, such as a discount on the order.
    /// </summary>
    public static decimal GetDestinationTaxFactor(this IEnumerable<LineItem> lineItems, bool containerPricesIncludeTax)
    {
        var amounts = lineItems
            .Where(li => LineItemTaxBasisExtensions.IsPricedLine(li) || li.LineItemType == LineItemType.GiftCard)
            .Select(li => (Amount: li.ToContainerAmount(li.Amount * li.Quantity, containerPricesIncludeTax), Factor: li.GetDestinationTaxFactor()))
            .ToList();
        var total = amounts.Sum(a => a.Amount);
        return total <= 0m || amounts.All(a => a.Factor == 1m) ? 1m : amounts.Sum(a => a.Amount * a.Factor) / total;
    }

    /// <summary>
    /// The factor for a discount: that of the line it belongs to, or of all lines together.
    /// </summary>
    public static decimal GetDiscountTaxFactor(
        this LineItem discount,
        LineItem? linkedLine,
        IEnumerable<LineItem> lineItems,
        bool containerPricesIncludeTax) =>
        discount.IsShippingDiscount() || discount.IsPaymentFeeDiscount()
            ? 1m
            : linkedLine?.GetDestinationTaxFactor() ?? lineItems.GetDestinationTaxFactor(containerPricesIncludeTax);

    /// <summary>
    /// Converts an amount in the line's own terms to what the buyer pays, rounded as the totals are.
    /// </summary>
    public static decimal ToDestinationAmount(
        this LineItem line,
        decimal amount,
        ICurrencyService currencyService,
        string currencyCode) =>
        line.GetReplacedHomeTaxRate() is { } homeTaxRate
            ? CrossBorderTax.Convert(amount, homeTaxRate, line.TaxRate, currencyService, currencyCode).Gross
            : amount;
}
