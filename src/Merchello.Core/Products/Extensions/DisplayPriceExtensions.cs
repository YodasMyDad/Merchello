using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Services;

namespace Merchello.Core.Products.Extensions;

/// <summary>
/// Extension methods for calculating tax-inclusive display prices.
/// </summary>
public static class DisplayPriceExtensions
{
    /// <summary>
    /// Calculates the display price for a product variant.
    /// Applies tax (if DisplayPricesIncTax) then currency conversion.
    /// </summary>
    public static async Task<ProductDisplayPrice> GetDisplayPriceAsync(
        this Product product,
        StorefrontDisplayContext displayContext,
        ITaxService taxService,
        ICurrencyService currencyService,
        CancellationToken ct = default)
    {
        // Resolve active selling price and compare-at price honoring scheduled sale windows (SaleStartUtc / SaleEndUtc)
        var effectiveSale = product.GetEffectiveSalePricing();
        var netPrice = effectiveSale.EffectivePrice;
        var netCompareAtPrice = effectiveSale.CompareAtPrice;

        // Get applicable tax rate for customer's location
        decimal taxRate = 0m;
        var needsTaxRate = (displayContext.DisplayPricesIncTax || displayContext.CatalogPricesIncludeTax) &&
            product.ProductRoot?.TaxGroupId is Guid;
        if (needsTaxRate && product.ProductRoot?.TaxGroupId is Guid taxGroupId)
        {
            taxRate = await taxService.GetApplicableRateAsync(
                taxGroupId,
                displayContext.HomeTaxCountryCode ?? displayContext.TaxCountryCode,
                displayContext.HomeTaxCountryCode == null ? displayContext.TaxRegionCode : null,
                ct);
        }

        // When catalog prices already include tax (P4.1 gross base pricing), NEVER multiply by (1 + taxRate) again!
        decimal priceWithTax;
        decimal? compareAtPriceWithTax;
        decimal displayPrice;
        decimal? displayCompareAtPrice;
        decimal taxAmount;

        var homeTaxRate = displayContext.CatalogPricesIncludeTax
            ? await displayContext.GetCrossBorderHomeTaxRateAsync(product.ProductRoot?.TaxGroupId, taxService, ct)
            : null;
        if (CrossBorderTax.Applies(homeTaxRate, taxRate))
        {
            (displayPrice, taxAmount) = ReplaceHomeTax(netPrice * displayContext.ExchangeRate, displayContext, homeTaxRate.Value, taxRate, currencyService);
            displayCompareAtPrice = netCompareAtPrice.HasValue
                ? ReplaceHomeTax(netCompareAtPrice.Value * displayContext.ExchangeRate, displayContext, homeTaxRate.Value, taxRate, currencyService).Price
                : null;
        }
        else if (displayContext.CatalogPricesIncludeTax)
        {
            priceWithTax = displayContext.DisplayPricesIncTax || taxRate <= 0m
                ? netPrice
                : netPrice / (1m + (taxRate / 100m));
            compareAtPriceWithTax = netCompareAtPrice.HasValue
                ? (displayContext.DisplayPricesIncTax || taxRate <= 0m
                    ? netCompareAtPrice.Value
                    : netCompareAtPrice.Value / (1m + (taxRate / 100m)))
                : null;

            displayPrice = currencyService.Round(priceWithTax * displayContext.ExchangeRate, displayContext.CurrencyCode);
            displayCompareAtPrice = compareAtPriceWithTax.HasValue
                ? currencyService.Round(compareAtPriceWithTax.Value * displayContext.ExchangeRate, displayContext.CurrencyCode)
                : null;

            if (displayContext.DisplayPricesIncTax && taxRate > 0m)
            {
                var displayNet = currencyService.Round(displayPrice / (1m + (taxRate / 100m)), displayContext.CurrencyCode);
                taxAmount = Math.Max(0m, displayPrice - displayNet);
            }
            else
            {
                taxAmount = 0m;
            }
        }
        else
        {
            // Calculate tax-inclusive prices from NET base catalog price
            var taxMultiplier = displayContext.DisplayPricesIncTax ? 1 + (taxRate / 100m) : 1m;
            priceWithTax = netPrice * taxMultiplier;
            compareAtPriceWithTax = netCompareAtPrice * taxMultiplier;

            // Convert to display currency
            displayPrice = currencyService.Round(
                priceWithTax * displayContext.ExchangeRate,
                displayContext.CurrencyCode);
            displayCompareAtPrice = compareAtPriceWithTax.HasValue
                ? currencyService.Round(compareAtPriceWithTax.Value * displayContext.ExchangeRate, displayContext.CurrencyCode)
                : (decimal?)null;

            // Calculate tax amount in display currency (on current selling price)
            taxAmount = displayContext.DisplayPricesIncTax
                ? currencyService.Round((netPrice * (taxRate / 100m)) * displayContext.ExchangeRate, displayContext.CurrencyCode)
                : 0m;
        }

        return new ProductDisplayPrice(
            displayPrice,
            displayCompareAtPrice,
            displayContext.DisplayPricesIncTax && taxRate > 0,
            taxRate,
            taxAmount,
            displayContext.CurrencyCode,
            displayContext.CurrencySymbol,
            displayContext.DecimalPlaces);
    }

    /// <summary>
    /// Calculates the display price adjustment for an add-on option.
    /// Applies tax (if DisplayPricesIncTax) and currency conversion.
    /// </summary>
    /// <param name="priceAdjustment">The NET price adjustment amount</param>
    /// <param name="displayContext">The storefront display context</param>
    /// <param name="taxRate">The applicable tax rate percentage</param>
    /// <param name="currencyService">Currency service for rounding</param>
    /// <returns>The display price adjustment in the customer's currency</returns>
    public static decimal GetDisplayPriceAdjustment(
        decimal priceAdjustment,
        StorefrontDisplayContext displayContext,
        decimal taxRate,
        ICurrencyService currencyService) =>
        GetDisplayPriceAdjustment(priceAdjustment, displayContext, taxRate, currencyService, homeTaxRate: null);

    /// <summary>
    /// The same, with the rate from <see cref="GetCrossBorderHomeTaxRateAsync"/>.
    /// </summary>
    /// <param name="priceAdjustment">The price adjustment, in the terms of the catalog's prices</param>
    /// <param name="displayContext">The storefront display context</param>
    /// <param name="taxRate">The applicable tax rate percentage</param>
    /// <param name="currencyService">Currency service for rounding</param>
    /// <param name="homeTaxRate">The home tax rate to replace, or null</param>
    public static decimal GetDisplayPriceAdjustment(
        decimal priceAdjustment,
        StorefrontDisplayContext displayContext,
        decimal taxRate,
        ICurrencyService currencyService,
        decimal? homeTaxRate)
    {
        if (priceAdjustment == 0) return 0;

        if (displayContext.CatalogPricesIncludeTax && CrossBorderTax.Applies(homeTaxRate, taxRate))
        {
            return ReplaceHomeTax(priceAdjustment * displayContext.ExchangeRate, displayContext, homeTaxRate.Value, taxRate, currencyService).Price;
        }

        decimal adjustedAmount;
        if (displayContext.CatalogPricesIncludeTax)
        {
            var baseAmount = displayContext.DisplayPricesIncTax || taxRate <= 0m
                ? priceAdjustment
                : priceAdjustment / (1m + (taxRate / 100m));
            adjustedAmount = baseAmount * displayContext.ExchangeRate;
        }
        else
        {
            var taxMultiplier = displayContext.DisplayPricesIncTax ? 1 + (taxRate / 100m) : 1m;
            adjustedAmount = priceAdjustment * taxMultiplier * displayContext.ExchangeRate;
        }

        return currencyService.Round(adjustedAmount, displayContext.CurrencyCode);
    }

    /// <summary>
    /// Computes the catalog-to-display price multiplier accounting for <see cref="StorefrontDisplayContext.CatalogPricesIncludeTax"/>,
    /// <see cref="StorefrontDisplayContext.DisplayPricesIncTax"/>, and <see cref="StorefrontDisplayContext.ExchangeRate"/>.
    /// Single source of truth for price range sliders, category chips, and storefront filter UIs.
    /// </summary>
    public static decimal GetCatalogPriceDisplayMultiplier(
        this StorefrontDisplayContext displayContext,
        decimal taxRate,
        bool hasMixedTaxRates = false) =>
        displayContext.GetCatalogPriceDisplayMultiplier(taxRate, hasMixedTaxRates, homeTaxRate: null);

    /// <summary>
    /// The same, with the rate from <see cref="GetCrossBorderHomeTaxRateAsync"/>.
    /// </summary>
    public static decimal GetCatalogPriceDisplayMultiplier(
        this StorefrontDisplayContext displayContext,
        decimal taxRate,
        bool hasMixedTaxRates,
        decimal? homeTaxRate)
    {
        if (displayContext.CatalogPricesIncludeTax && !hasMixedTaxRates && CrossBorderTax.Applies(homeTaxRate, taxRate))
        {
            var netMultiplier = displayContext.ExchangeRate / (1m + (homeTaxRate.Value / 100m));
            return displayContext.DisplayPricesIncTax ? netMultiplier * (1m + (taxRate / 100m)) : netMultiplier;
        }

        decimal taxMultiplier;
        if (displayContext.CatalogPricesIncludeTax)
        {
            taxMultiplier = displayContext.DisplayPricesIncTax || hasMixedTaxRates || taxRate <= 0m
                ? 1m
                : 1m / (1m + (taxRate / 100m));
        }
        else
        {
            taxMultiplier = displayContext.DisplayPricesIncTax && !hasMixedTaxRates && taxRate > 0m
                ? 1m + (taxRate / 100m)
                : 1m;
        }

        return taxMultiplier * displayContext.ExchangeRate;
    }

    /// <summary>
    /// Returns the home tax rate inside catalog prices when cross-border dynamic VAT replaces it, or null.
    /// </summary>
    public static async Task<decimal?> GetCrossBorderHomeTaxRateAsync(
        this StorefrontDisplayContext displayContext,
        Guid? taxGroupId,
        ITaxService taxService,
        CancellationToken ct = default) =>
        CrossBorderTax.ReplacesHomeTax(displayContext.CrossBorderHomeTaxCountryCode, displayContext.TaxCountryCode) &&
        taxGroupId is { } id &&
        id != Guid.Empty
            ? await taxService.GetApplicableRateAsync(id, displayContext.CrossBorderHomeTaxCountryCode, null, ct)
            : null;

    private static (decimal Price, decimal Tax) ReplaceHomeTax(
        decimal displayAmount,
        StorefrontDisplayContext displayContext,
        decimal homeTaxRate,
        decimal taxRate,
        ICurrencyService currencyService)
    {
        var (net, tax, gross) = CrossBorderTax.Convert(
            currencyService.Round(displayAmount, displayContext.CurrencyCode), homeTaxRate, taxRate, currencyService, displayContext.CurrencyCode);
        return displayContext.DisplayPricesIncTax ? (gross, tax) : (net, 0m);
    }
}
