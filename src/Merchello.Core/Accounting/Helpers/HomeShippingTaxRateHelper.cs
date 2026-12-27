using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// Single source of truth for the home (origin) VAT rate embedded in gross shipping prices, resolved from the home
/// country's shipping tax configuration (or net-weighted across basket lines in proportional mode) when stripping or
/// re-basing embedded VAT (tax-exempt buyers, cross-border dynamic VAT).
/// </summary>
internal static class HomeShippingTaxRateHelper
{
    internal const string ProtectedHomeShippingTaxRateKey = "HomeShippingTaxRate";

    /// <summary>
    /// <see cref="ShippingTaxMode.FixedRate"/> returns its rate (a zero-rated shipping tax group's <c>FixedRate(0)</c> is an
    /// explicit 0%, never "no fixed rate"); <see cref="ShippingTaxMode.NotTaxed"/> returns 0; any other mode returns
    /// <c>null</c> so TaxCalculationService computes the net-weighted (proportional) home rate.
    /// </summary>
    public static decimal? ResolveHomeShippingTaxRate(ShippingTaxConfigurationResult? homeShippingTaxConfiguration)
        => homeShippingTaxConfiguration switch
        {
            { Mode: ShippingTaxMode.FixedRate } fixedRate => Math.Max(0m, fixedRate.Rate ?? 0m),
            { Mode: ShippingTaxMode.NotTaxed } => 0m,
            _ => null
        };

    /// <summary>
    /// Persists or clears the resolved home shipping tax rate in basket protected metadata so pre-selection
    /// shipping option display (UCP and web checkout) matches <c>TaxCalculationService</c> to the penny.
    /// </summary>
    public static void SaveProtectedHomeShippingTaxRate(IDictionary<string, string> protectedData, decimal? homeShippingTaxRate)
    {
        if (homeShippingTaxRate.HasValue)
        {
            protectedData[ProtectedHomeShippingTaxRateKey] = Math.Max(0m, homeShippingTaxRate.Value).ToString("G", CultureInfo.InvariantCulture);
        }
        else
        {
            protectedData.Remove(ProtectedHomeShippingTaxRateKey);
        }
    }

    public static decimal? ReadProtectedHomeShippingTaxRate(IReadOnlyDictionary<string, string>? protectedData) =>
        protectedData != null &&
        protectedData.TryGetValue(ProtectedHomeShippingTaxRateKey, out var raw) &&
        decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) &&
        rate >= 0m
            ? rate
            : null;

    /// <summary>
    /// Computes the net-weighted proportional home shipping tax rate and destination shipping tax rate
    /// across all sellable items in a basket, matching <c>TaxCalculationService.CalculateGrossOrderTax</c>
    /// and <c>TaxCalculationService.CalculateProportionalHomeShippingRate</c>.
    /// Returns <c>(null, null)</c> when there is nothing to weigh (e.g. an empty or all-free basket).
    /// </summary>
    public static (decimal? HomeRate, decimal? DestRate) ResolveProportionalShippingRates(
        IEnumerable<LineItem> lineItems,
        bool pricesIncludeTax,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup = null)
    {
        decimal totalWeight = 0m;
        decimal weightedHomeRateSum = 0m;
        decimal weightedDestRateSum = 0m;

        foreach (var li in lineItems)
        {
            if (li.LineItemType is not (LineItemType.Product or LineItemType.Custom or LineItemType.Addon))
            {
                continue;
            }

            var lineTotal = Math.Max(0m, li.Amount * li.Quantity);
            if (lineTotal <= 0m)
            {
                continue;
            }

            decimal homeRate = 0m;
            if (li.IsTaxable)
            {
                if (li.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var groupHomeRate))
                {
                    homeRate = Math.Max(0m, groupHomeRate);
                }
                else
                {
                    homeRate = Math.Max(0m, li.GetReplacedHomeTaxRate() ?? li.TaxRate);
                }
            }

            var destRate = li.IsTaxable ? Math.Max(0m, li.TaxRate) : 0m;
            var netWeight = li.GetPricesIncludeTax(pricesIncludeTax) && homeRate > 0m
                ? lineTotal / (1m + (homeRate / 100m))
                : lineTotal;

            totalWeight += netWeight;
            weightedHomeRateSum += netWeight * homeRate;
            weightedDestRateSum += netWeight * destRate;
        }

        if (totalWeight <= 0m)
        {
            return (null, null);
        }

        return (weightedHomeRateSum / totalWeight, weightedDestRateSum / totalWeight);
    }

    /// <summary>
    /// Calculates the display/quoted amount of a single shipping option after currency conversion, applying
    /// tax-exempt embedded VAT stripping, cross-border dynamic VAT re-basing, or exclusive tax-inclusive display
    /// in exact agreement with <c>TaxCalculationService</c>.
    /// </summary>
    public static decimal ApplyShippingOptionTaxAdjustment(
        decimal convertedCost,
        string currencyCode,
        ICurrencyService currencyService,
        bool shippingPricesIncludeTax,
        bool displayPricesIncTax,
        bool isTaxExempt,
        bool isShippingTaxable,
        bool enableCrossBorderDynamicVat,
        decimal? homeShippingTaxRate,
        decimal? destinationShippingTaxRate,
        bool ratesIncludeTax)
    {
        if (ratesIncludeTax || convertedCost <= 0m)
        {
            return convertedCost;
        }

        if (shippingPricesIncludeTax)
        {
            if (isTaxExempt)
            {
                var stripRate = homeShippingTaxRate ?? (destinationShippingTaxRate is > 0m ? destinationShippingTaxRate.Value : 0m);
                return stripRate > 0m
                    ? currencyService.Round(convertedCost / (1m + (stripRate / 100m)), currencyCode)
                    : convertedCost;
            }

            var effectiveDestRate = isShippingTaxable ? destinationShippingTaxRate : 0m;
            if (enableCrossBorderDynamicVat &&
                effectiveDestRate.HasValue &&
                CrossBorderTax.Applies(homeShippingTaxRate, effectiveDestRate.Value))
            {
                return CrossBorderTax.ConvertShipping(
                    convertedCost,
                    homeShippingTaxRate.Value,
                    effectiveDestRate.Value,
                    currencyService,
                    currencyCode);
            }

            return convertedCost;
        }

        if (displayPricesIncTax &&
            !isTaxExempt &&
            isShippingTaxable &&
            destinationShippingTaxRate is > 0m)
        {
            return currencyService.Round(
                convertedCost * (1m + (destinationShippingTaxRate.Value / 100m)),
                currencyCode);
        }

        return convertedCost;
    }
}
