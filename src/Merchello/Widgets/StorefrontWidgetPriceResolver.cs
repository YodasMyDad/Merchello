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
/// <c>MerchelloProductCard</c>, <c>MerchelloProductGrid</c>).
/// Routes through <see cref="IPriceResolutionService"/> when available so fixed Market Price Lists,
/// Market rounding rules, and Member Group / Customer Segment Price Lists match checkout and catalog
/// pricing, then applies or backs out tax consistently with <see cref="StorefrontDisplayContext.DisplayPricesIncTax"/>.
/// </summary>
internal static class StorefrontWidgetPriceResolver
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
}
