using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;

namespace Merchello.Widgets;

/// <summary>
/// Shared price resolution helper for SSR Razor pricing widgets (<c>MerchelloPrice</c>,
/// <c>MerchelloProductCard</c>, <c>MerchelloProductGrid</c>) and starter product views.
/// Routes through <see cref="IPriceResolutionService"/> when available so fixed Market Price Lists,
/// Market rounding rules, volume pricing tiers, and Member Group / Customer Segment Price Lists match
/// checkout and catalog pricing, then applies or backs out tax consistently with
/// <see cref="StorefrontDisplayContext.DisplayPricesIncTax"/>.
/// </summary>
public static class StorefrontWidgetPriceResolver
{
    public static async Task<StorefrontWidgetMemberPricingContext?> ResolveMemberContextAsync(
        ICheckoutMemberService? checkoutMemberService,
        ICustomerSegmentService? customerSegmentService,
        ICustomerService? customerService,
        CancellationToken ct = default)
    {
        if (checkoutMemberService == null)
        {
            return null;
        }

        IReadOnlyList<Guid>? segmentIds = null;
        IReadOnlyList<Guid>? memberGroupKeys = null;
        IReadOnlyList<string>? memberGroupNames = null;

        try
        {
            var (keys, names) = await checkoutMemberService.GetCurrentMemberGroupsAsync(ct);
            if (keys is { Count: > 0 })
            {
                memberGroupKeys = keys;
            }

            if (names is { Count: > 0 })
            {
                memberGroupNames = names;
            }

            if (customerSegmentService != null && customerService != null)
            {
                var memberKey = await checkoutMemberService.GetCurrentMemberKeyAsync(ct);
                if (memberKey.HasValue)
                {
                    var customer = await customerService.GetByMemberKeyAsync(memberKey.Value, ct);
                    if (customer != null && !customer.IsAnonymized)
                    {
                        var ids = await customerSegmentService.GetCustomerSegmentIdsAsync(customer.Id, ct);
                        if (ids is { Count: > 0 })
                        {
                            segmentIds = ids;
                        }
                    }
                }
            }
        }
        catch
        {
            // Safe fallback outside an authenticated HTTP request (e.g. unit tests or background rendering).
            return null;
        }

        if (segmentIds == null && memberGroupKeys == null && memberGroupNames == null)
        {
            return null;
        }

        return new StorefrontWidgetMemberPricingContext(segmentIds, memberGroupKeys, memberGroupNames);
    }

    public static async Task<ProductDisplayPrice> ResolveDisplayPriceAsync(
        Product product,
        StorefrontDisplayContext displayContext,
        ITaxService taxService,
        ICurrencyService currencyService,
        IPriceResolutionService? priceResolutionService = null,
        StorefrontWidgetMemberPricingContext? memberContext = null,
        IDictionary<Guid, decimal>? taxRateCache = null,
        CancellationToken ct = default)
    {
        if (priceResolutionService == null)
        {
            return await product.GetDisplayPriceAsync(displayContext, taxService, currencyService, ct);
        }

        var resolved = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = product.Id,
            BasePriceInStoreCurrency = product.Price,
            CompareAtPriceInStoreCurrency = product.OnSale ? product.PreviousPrice : null,
            StoreCurrencyCode = displayContext.StoreCurrencyCode,
            TargetCurrencyCode = displayContext.CurrencyCode,
            Quantity = 1,
            CountryCode = displayContext.TaxCountryCode,
            CustomerSegmentIds = memberContext?.CustomerSegmentIds,
            MemberGroupKeys = memberContext?.MemberGroupKeys,
            MemberGroupNames = memberContext?.MemberGroupNames,
            StorePricesIncludeTax = displayContext.CatalogPricesIncludeTax
        }, ct);

        if (resolved == null ||
            (!resolved.IsFixedPresentmentOverride && !resolved.MarketId.HasValue && !resolved.PriceListId.HasValue))
        {
            return await product.GetDisplayPriceAsync(displayContext, taxService, currencyService, ct);
        }

        var effectiveCurrencyCode = !string.IsNullOrWhiteSpace(resolved.CurrencyCode)
            ? resolved.CurrencyCode
            : displayContext.CurrencyCode;

        var currencySymbol = displayContext.CurrencySymbol;
        var decimalPlaces = displayContext.DecimalPlaces;
        if (!string.Equals(effectiveCurrencyCode, displayContext.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            var info = currencyService.GetCurrency(effectiveCurrencyCode);
            if (info != null)
            {
                currencySymbol = info.Symbol;
                decimalPlaces = info.DecimalPlaces;
            }
        }

        decimal taxRate = 0m;
        if ((displayContext.DisplayPricesIncTax || resolved.PricesIncludeTax) &&
            product.ProductRoot?.TaxGroupId is Guid taxGroupId &&
            taxGroupId != Guid.Empty)
        {
            if (taxRateCache != null && taxRateCache.TryGetValue(taxGroupId, out var cachedRate))
            {
                taxRate = cachedRate;
            }
            else
            {
                taxRate = await taxService.GetApplicableRateAsync(
                    taxGroupId,
                    displayContext.TaxCountryCode,
                    displayContext.TaxRegionCode,
                    ct);
                taxRateCache?.TryAdd(taxGroupId, taxRate);
            }
        }

        var resolvedAmount = resolved.UnitPrice;
        var resolvedCompareAt = resolved.CompareAtPrice;
        decimal finalAmount;
        decimal? finalCompareAt;
        decimal taxAmount;
        bool includesTax;

        if (resolved.PricesIncludeTax)
        {
            if (displayContext.DisplayPricesIncTax || taxRate <= 0m)
            {
                finalAmount = resolvedAmount;
                finalCompareAt = resolvedCompareAt;
                if (displayContext.DisplayPricesIncTax && taxRate > 0m)
                {
                    var net = currencyService.Round(finalAmount / (1m + (taxRate / 100m)), effectiveCurrencyCode);
                    taxAmount = Math.Max(0m, finalAmount - net);
                    includesTax = true;
                }
                else
                {
                    taxAmount = 0m;
                    includesTax = false;
                }
            }
            else
            {
                finalAmount = currencyService.Round(resolvedAmount / (1m + (taxRate / 100m)), effectiveCurrencyCode);
                finalCompareAt = resolvedCompareAt.HasValue
                    ? currencyService.Round(resolvedCompareAt.Value / (1m + (taxRate / 100m)), effectiveCurrencyCode)
                    : null;
                taxAmount = 0m;
                includesTax = false;
            }
        }
        else
        {
            if (displayContext.DisplayPricesIncTax && taxRate > 0m)
            {
                var multiplier = 1m + (taxRate / 100m);
                finalAmount = currencyService.Round(resolvedAmount * multiplier, effectiveCurrencyCode);
                finalCompareAt = resolvedCompareAt.HasValue
                    ? currencyService.Round(resolvedCompareAt.Value * multiplier, effectiveCurrencyCode)
                    : null;
                taxAmount = currencyService.Round(resolvedAmount * (taxRate / 100m), effectiveCurrencyCode);
                includesTax = true;
            }
            else
            {
                finalAmount = resolvedAmount;
                finalCompareAt = resolvedCompareAt;
                taxAmount = 0m;
                includesTax = false;
            }
        }

        return new ProductDisplayPrice(
            Amount: finalAmount,
            CompareAtAmount: finalCompareAt,
            IncludesTax: includesTax,
            TaxRate: taxRate,
            TaxAmount: taxAmount,
            CurrencyCode: effectiveCurrencyCode,
            CurrencySymbol: currencySymbol,
            DecimalPlaces: decimalPlaces);
    }

    /// <summary>
    /// Resolves tax-adjusted, display-currency formatted quantity-break price tiers
    /// (<see cref="PriceListEntry.MinQuantity"/>) for a product variant.
    /// Returns an empty list when no quantity breaks above 1 apply.
    /// </summary>
    public static async Task<IReadOnlyList<ProductDisplayPriceTier>> ResolveDisplayPriceTiersAsync(
        Product product,
        StorefrontDisplayContext displayContext,
        ITaxService taxService,
        ICurrencyService currencyService,
        IPriceResolutionService? priceResolutionService,
        decimal baseDisplayUnitPrice,
        StorefrontWidgetMemberPricingContext? memberContext = null,
        IDictionary<Guid, decimal>? taxRateCache = null,
        CancellationToken ct = default)
    {
        if (priceResolutionService == null)
        {
            return [];
        }

        var resolvedTiers = await priceResolutionService.ResolvePriceTiersAsync(new PriceResolutionRequest
        {
            ProductId = product.Id,
            BasePriceInStoreCurrency = product.Price,
            CompareAtPriceInStoreCurrency = product.OnSale ? product.PreviousPrice : null,
            StoreCurrencyCode = displayContext.StoreCurrencyCode,
            TargetCurrencyCode = displayContext.CurrencyCode,
            Quantity = 1,
            CountryCode = displayContext.TaxCountryCode,
            CustomerSegmentIds = memberContext?.CustomerSegmentIds,
            MemberGroupKeys = memberContext?.MemberGroupKeys,
            MemberGroupNames = memberContext?.MemberGroupNames,
            StorePricesIncludeTax = displayContext.CatalogPricesIncludeTax
        }, ct);

        if (resolvedTiers is not { Count: >= 2 })
        {
            return [];
        }

        decimal taxRate = 0m;
        var needsTaxRate = (displayContext.DisplayPricesIncTax || resolvedTiers.Any(t => t.PricesIncludeTax)) &&
            product.ProductRoot?.TaxGroupId is Guid;
        if (needsTaxRate && product.ProductRoot?.TaxGroupId is Guid taxGroupId && taxGroupId != Guid.Empty)
        {
            if (taxRateCache != null && taxRateCache.TryGetValue(taxGroupId, out var cachedRate))
            {
                taxRate = cachedRate;
            }
            else
            {
                taxRate = await taxService.GetApplicableRateAsync(
                    taxGroupId,
                    displayContext.TaxCountryCode,
                    displayContext.TaxRegionCode,
                    ct);
                taxRateCache?.TryAdd(taxGroupId, taxRate);
            }
        }

        var displayTiers = new List<ProductDisplayPriceTier>(resolvedTiers.Count);
        foreach (var tier in resolvedTiers)
        {
            var effectiveCurrencyCode = !string.IsNullOrWhiteSpace(tier.CurrencyCode)
                ? tier.CurrencyCode
                : displayContext.CurrencyCode;

            var currencySymbol = displayContext.CurrencySymbol;
            var decimalPlaces = displayContext.DecimalPlaces;
            if (!string.Equals(effectiveCurrencyCode, displayContext.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                var info = currencyService.GetCurrency(effectiveCurrencyCode);
                if (info != null)
                {
                    currencySymbol = info.Symbol;
                    decimalPlaces = info.DecimalPlaces;
                }
            }

            var (finalAmount, finalCompareAt, includesTax) = ApplyDisplayTaxAdjustment(
                tier.UnitPrice,
                tier.CompareAtPrice,
                tier.PricesIncludeTax,
                displayContext.DisplayPricesIncTax,
                taxRate,
                effectiveCurrencyCode,
                currencyService);

            var referenceUnitPrice = displayTiers.Count > 0
                ? displayTiers[0].UnitPrice
                : (baseDisplayUnitPrice > 0m ? baseDisplayUnitPrice : finalAmount);
            int? savingsPct = referenceUnitPrice > 0m && finalAmount < referenceUnitPrice
                ? (int)Math.Round((1m - (finalAmount / referenceUnitPrice)) * 100m, MidpointRounding.AwayFromZero)
                : null;
            if (savingsPct is <= 0)
            {
                savingsPct = null;
            }

            displayTiers.Add(new ProductDisplayPriceTier(
                MinQuantity: tier.MinQuantity,
                MaxQuantity: tier.MaxQuantity,
                UnitPrice: finalAmount,
                FormattedUnitPrice: currencyService.FormatWithSymbol(finalAmount, currencySymbol, decimalPlaces),
                CompareAtPrice: finalCompareAt,
                FormattedCompareAtPrice: finalCompareAt.HasValue
                    ? currencyService.FormatWithSymbol(finalCompareAt.Value, currencySymbol, decimalPlaces)
                    : null,
                SavingsPercentage: savingsPct,
                CurrencyCode: effectiveCurrencyCode,
                CurrencySymbol: currencySymbol,
                DecimalPlaces: decimalPlaces,
                IncludesTax: includesTax));
        }

        return displayTiers;
    }

    private static (decimal FinalAmount, decimal? FinalCompareAt, bool IncludesTax) ApplyDisplayTaxAdjustment(
        decimal resolvedAmount,
        decimal? resolvedCompareAt,
        bool sourcePricesIncludeTax,
        bool displayPricesIncTax,
        decimal taxRate,
        string currencyCode,
        ICurrencyService currencyService)
    {
        if (sourcePricesIncludeTax)
        {
            if (displayPricesIncTax || taxRate <= 0m)
            {
                return (resolvedAmount, resolvedCompareAt, displayPricesIncTax && taxRate > 0m);
            }

            var divisor = 1m + (taxRate / 100m);
            return (
                currencyService.Round(resolvedAmount / divisor, currencyCode),
                resolvedCompareAt.HasValue ? currencyService.Round(resolvedCompareAt.Value / divisor, currencyCode) : null,
                false);
        }

        if (displayPricesIncTax && taxRate > 0m)
        {
            var multiplier = 1m + (taxRate / 100m);
            return (
                currencyService.Round(resolvedAmount * multiplier, currencyCode),
                resolvedCompareAt.HasValue ? currencyService.Round(resolvedCompareAt.Value * multiplier, currencyCode) : null,
                true);
        }

        return (resolvedAmount, resolvedCompareAt, false);
    }
}
