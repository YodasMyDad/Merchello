using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Helpers;

/// <summary>
/// Single source of truth for Subscribe &amp; Save selling plan unit price, discount, savings percentage,
/// and $0 upfront free trial calculations.
/// </summary>
public static class SellingPlanPricingHelper
{
    /// <summary>
    /// Applies a selling plan's pricing adjustment to a base unit price in store currency (or display currency
    /// when <paramref name="exchangeRateFromStore"/> is supplied for fixed store-currency adjustments).
    /// </summary>
    public static decimal ApplyDiscount(
        decimal baseUnitPrice,
        SellingPlanDiscountType discountType,
        decimal discountValue,
        string currencyCode,
        ICurrencyService? currencyService = null,
        decimal exchangeRateFromStore = 1m)
    {
        if (baseUnitPrice <= 0m)
        {
            return 0m;
        }

        var effectiveValue = Math.Max(0m, discountValue);
        decimal adjusted = discountType switch
        {
            SellingPlanDiscountType.Percentage =>
                baseUnitPrice * (1m - (Math.Clamp(effectiveValue, 0m, 100m) / 100m)),
            SellingPlanDiscountType.FixedAmount =>
                baseUnitPrice - (effectiveValue * Math.Max(0m, exchangeRateFromStore)),
            SellingPlanDiscountType.FixedPrice =>
                effectiveValue * Math.Max(0m, exchangeRateFromStore),
            _ => baseUnitPrice
        };

        adjusted = Math.Max(0m, adjusted);
        return currencyService != null && !string.IsNullOrWhiteSpace(currencyCode)
            ? currencyService.Round(adjusted, currencyCode)
            : Math.Round(adjusted, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Computes both the recurring unit price and the upfront checkout unit price (0 when <paramref name="isZeroUpfrontTrial"/>
    /// and <paramref name="trialDays"/> &gt; 0).
    /// </summary>
    public static (decimal UpfrontUnitPrice, decimal RecurringUnitPrice, decimal SavingsPercentage) ComputePrices(
        decimal baseUnitPrice,
        SellingPlanDiscountType discountType,
        decimal discountValue,
        int? trialDays,
        bool isZeroUpfrontTrial,
        string currencyCode,
        ICurrencyService? currencyService = null,
        decimal exchangeRateFromStore = 1m)
    {
        var recurring = ApplyDiscount(
            baseUnitPrice,
            discountType,
            discountValue,
            currencyCode,
            currencyService,
            exchangeRateFromStore);

        var upfront = isZeroUpfrontTrial && trialDays is > 0 ? 0m : recurring;

        var savingsPct = baseUnitPrice > 0m && recurring < baseUnitPrice
            ? Math.Round(((baseUnitPrice - recurring) / baseUnitPrice) * 100m, 0, MidpointRounding.AwayFromZero)
            : 0m;

        return (upfront, recurring, Math.Clamp(savingsPct, 0m, 100m));
    }

    /// <summary>
    /// Adjusts a store-to-target exchange rate for tax-inclusivity differences between the store's catalog
    /// tax basis (<paramref name="storePricesIncludeTax"/>) and the target market/display price tax basis
    /// (<paramref name="targetPricesIncludeTax"/>) so fixed-amount and fixed-price selling plan adjustments
    /// match the target price's tax basis:
    /// <list type="bullet">
    ///   <item><c>storeNet -&gt; targetGross</c>: multiplies by <c>1 + (destinationTaxRate / 100)</c>.</item>
    ///   <item><c>storeGross -&gt; targetNet</c>: divides by <c>1 + (homeTaxRate / 100)</c>.</item>
    /// </list>
    /// </summary>
    public static decimal ComputeTaxAdjustedExchangeRate(
        decimal baseExchangeRateFromStore,
        bool storePricesIncludeTax,
        bool targetPricesIncludeTax,
        decimal destinationTaxRate,
        decimal homeTaxRate)
    {
        var safeRate = Math.Max(0m, baseExchangeRateFromStore);
        if (safeRate <= 0m || storePricesIncludeTax == targetPricesIncludeTax)
        {
            return safeRate;
        }

        if (!storePricesIncludeTax && targetPricesIncludeTax)
        {
            return destinationTaxRate > 0m
                ? safeRate * (1m + (destinationTaxRate / 100m))
                : safeRate;
        }

        // storePricesIncludeTax && !targetPricesIncludeTax
        return homeTaxRate > 0m
            ? safeRate / (1m + (homeTaxRate / 100m))
            : safeRate;
    }
}
