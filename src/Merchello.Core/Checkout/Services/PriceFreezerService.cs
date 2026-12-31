using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Helpers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Default implementation of <see cref="IPriceFreezerService"/> managing frozen basket line item prices.
/// </summary>
public class PriceFreezerService(
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null,
    IPriceResolutionService? priceResolutionService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IExchangeRateCache? exchangeRateCache = null,
    ICurrencyService? currencyService = null,
    ICustomerSegmentService? customerSegmentService = null,
    ICheckoutMemberService? checkoutMemberService = null,
    ITaxService? taxService = null) : IPriceFreezerService
{
    /// <inheritdoc />
    public void FreezePrice(LineItem lineItem, decimal unitPrice, DateTime? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(lineItem);

        lineItem.Amount = unitPrice;
        lineItem.FrozenUnitPrice = unitPrice;
        lineItem.PriceFrozenAtUtc = utcNow ?? DateTime.UtcNow;
    }

    /// <inheritdoc />
    public bool IsPriceFreezeActive(LineItem lineItem, int durationMinutes, DateTime? utcNow = null)
    {
        if (lineItem == null || !lineItem.FrozenUnitPrice.HasValue || !lineItem.PriceFrozenAtUtc.HasValue)
        {
            return false;
        }

        if (durationMinutes <= 0)
        {
            return true;
        }

        var now = utcNow ?? DateTime.UtcNow;
        var elapsed = now - lineItem.PriceFrozenAtUtc.Value;
        return elapsed <= TimeSpan.FromMinutes(durationMinutes);
    }

    /// <inheritdoc />
    public async Task<int> ThawPricesAsync(
        ThawPricesParameters parameters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(parameters.Basket);

        var now = parameters.UtcNow ?? DateTime.UtcNow;
        var itemsToThaw = parameters.Basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product && li.FrozenUnitPrice.HasValue)
            .Where(li => parameters.Force || !IsPriceFreezeActive(li, parameters.FreezeDurationMinutes, now))
            .ToList();

        if (itemsToThaw.Count == 0)
        {
            return 0;
        }

        Dictionary<Guid, (decimal Price, decimal? PreviousPrice)> livePrices = [];
        if (parameters.RefreshFromCatalog && efCoreScopeProvider != null)
        {
            var productIds = itemsToThaw
                .Where(li => li.ProductId.HasValue)
                .Select(li => li.ProductId!.Value)
                .Distinct()
                .ToList();

            if (productIds.Count > 0)
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var rows = await scope.ExecuteWithContextAsync(async db =>
                    await db.Products
                        .AsNoTracking()
                        .Where(p => productIds.Contains(p.Id))
                        .Select(p => new { p.Id, p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc })
                        .ToListAsync(cancellationToken));
                scope.Complete();

                var nowUtc = DateTime.UtcNow;
                livePrices = rows.ToDictionary(p => p.Id, p =>
                {
                    var sale = Products.Extensions.ProductSalePricingExtensions.GetEffectiveSalePricing(
                        p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc, nowUtc);
                    return (sale.EffectivePrice, sale.CompareAtPrice);
                });
            }
        }

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? parameters.Basket.Currency ?? "USD";
        var targetCurrency = string.IsNullOrWhiteSpace(parameters.Basket.Currency)
            ? storeCurrency
            : parameters.Basket.Currency;

        IReadOnlyList<Guid>? segmentIds = null;
        if (parameters.Basket.CustomerId.HasValue && customerSegmentService != null)
        {
            var ids = await customerSegmentService.GetCustomerSegmentIdsAsync(parameters.Basket.CustomerId.Value, cancellationToken);
            if (ids is { Count: > 0 }) segmentIds = ids;
        }

        IReadOnlyList<Guid>? memberGroupKeys = null;
        IReadOnlyList<string>? memberGroupNames = null;
        if (checkoutMemberService != null)
        {
            var (keys, names) = await checkoutMemberService.GetCurrentMemberGroupsAsync(cancellationToken);
            if (keys is { Count: > 0 }) memberGroupKeys = keys;
            if (names is { Count: > 0 }) memberGroupNames = names;
        }

        var storePricesIncludeTax = runtime?.Merchello.PricesIncludeTax ?? parameters.Basket.PricesIncludeTax;
        var homeTaxCountryCode = !string.IsNullOrWhiteSpace(runtime?.Merchello.HomeTaxCountryCode)
            ? runtime.Merchello.HomeTaxCountryCode
            : (runtime?.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode);
        var destinationCountryCode = parameters.Basket.ShippingAddress?.CountryCode;
        var destinationRegionCode = parameters.Basket.ShippingAddress?.CountyState?.RegionCode;
        var resolvedResults = new List<ResolvedProductPrice>();

        BasketPricingContextHelper.KeepTaxBasisOfPricedLines(parameters.Basket, storePricesIncludeTax);
        foreach (var item in itemsToThaw)
        {
            if (item.ProductId.HasValue && livePrices.TryGetValue(item.ProductId.Value, out var live))
            {
                item.Amount = live.Price;

                decimal? resolvedPresentmentToStoreRate = null;
                var targetPricesIncludeTax = storePricesIncludeTax;
                if (priceResolutionService != null)
                {
                    var resolved = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
                    {
                        ProductId = item.ProductId.Value,
                        BasePriceInStoreCurrency = live.Price,
                        CompareAtPriceInStoreCurrency = live.PreviousPrice,
                        StoreCurrencyCode = storeCurrency,
                        TargetCurrencyCode = targetCurrency,
                        CountryCode = parameters.Basket.ShippingAddress?.CountryCode,
                        MarketId = parameters.Basket.MarketId,
                        Quantity = Math.Max(1, item.Quantity),
                        CustomerSegmentIds = segmentIds,
                        MemberGroupKeys = memberGroupKeys,
                        MemberGroupNames = memberGroupNames,
                        StorePricesIncludeTax = storePricesIncludeTax
                    }, cancellationToken);

                    resolvedResults.Add(resolved);
                    targetPricesIncludeTax = resolved.PricesIncludeTax;

                    if (resolved.IsFixedPresentmentOverride &&
                        string.Equals(resolved.CurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                        {
                            item.PresentmentUnitPriceOverride = resolved.UnitPrice;
                            item.PriceListId = resolved.PriceListId;
                            item.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = targetCurrency;
                            item.Amount = resolved.UnitPrice;
                            resolvedPresentmentToStoreRate = 1m;
                        }
                        else if (exchangeRateCache != null)
                        {
                            var presentmentToStore = await exchangeRateCache.GetRateAsync(targetCurrency, storeCurrency, cancellationToken);
                            if (presentmentToStore is > 0m)
                            {
                                item.PresentmentUnitPriceOverride = resolved.UnitPrice;
                                item.PriceListId = resolved.PriceListId;
                                item.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = targetCurrency;
                                var converted = resolved.UnitPrice * presentmentToStore.Value;
                                item.Amount = currencyService != null
                                    ? currencyService.Round(converted, storeCurrency)
                                    : Math.Round(converted, 2, MidpointRounding.AwayFromZero);
                                resolvedPresentmentToStoreRate = presentmentToStore.Value;
                            }
                            else
                            {
                                // FX unavailable: do not leave a foreign fixed override paired with unconverted live store price.
                                item.PresentmentUnitPriceOverride = null;
                                item.PriceListId = null;
                                item.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                                targetPricesIncludeTax = resolved.PriceListId.HasValue ? storePricesIncludeTax : targetPricesIncludeTax;
                            }
                        }
                        else
                        {
                            item.PresentmentUnitPriceOverride = null;
                            item.PriceListId = null;
                            item.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                            targetPricesIncludeTax = resolved.PriceListId.HasValue ? storePricesIncludeTax : targetPricesIncludeTax;
                        }
                    }
                    else
                    {
                        item.PresentmentUnitPriceOverride = null;
                        item.PriceListId = null;
                        item.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                    }
                }

                if (priceResolutionService != null)
                {
                    item.SetPricesIncludeTax(targetPricesIncludeTax);
                }

                // Re-apply Selling Plan discounts & $0 upfront free trials after thawing base catalog/PriceList prices
                // so expired price freezes never overcharge Subscribe & Save or $0 trial shoppers full retail upfront.
                await ReapplySellingPlanPricingAfterThawAsync(
                    item,
                    storeCurrency,
                    targetCurrency,
                    resolvedPresentmentToStoreRate,
                    storePricesIncludeTax,
                    targetPricesIncludeTax,
                    homeTaxCountryCode,
                    destinationCountryCode,
                    destinationRegionCode,
                    cancellationToken);
            }

            item.FrozenUnitPrice = null;
            item.PriceFrozenAtUtc = null;
            item.ExtendedData.Remove(Constants.ExtendedDataKeys.FrozenPriceFromQuantity);
            item.DateUpdated = now;
        }

        if (resolvedResults.Count > 0)
        {
            BasketPricingContextHelper.ApplyDeterministicBasketContext(
                parameters.Basket,
                resolvedResults,
                storePricesIncludeTax,
                allowExplicitCountryReset: false);
        }

        return itemsToThaw.Count;
    }

    private async Task ReapplySellingPlanPricingAfterThawAsync(
        LineItem lineItem,
        string storeCurrency,
        string targetCurrency,
        decimal? presentmentToStoreRate,
        bool storePricesIncludeTax,
        bool targetPricesIncludeTax,
        string? homeTaxCountryCode,
        string? destinationCountryCode,
        string? destinationRegionCode,
        CancellationToken ct)
    {
        if (!lineItem.IsSubscriptionLine())
        {
            return;
        }

        var (discountType, discountValue) = lineItem.GetSellingPlanDiscount();
        var isZeroUpfront = lineItem.IsZeroUpfrontTrialLine();
        var hasSellingPlan = lineItem.GetSellingPlanId().HasValue;
        if (!hasSellingPlan && !isZeroUpfront && discountType == SellingPlanDiscountType.None)
        {
            return;
        }

        decimal destinationTaxRate = 0m;
        decimal homeTaxRate = 0m;
        if (storePricesIncludeTax != targetPricesIncludeTax &&
            discountType is SellingPlanDiscountType.FixedAmount or SellingPlanDiscountType.FixedPrice)
        {
            var taxGroupId = lineItem.TaxGroupId is { } tgId && tgId != Guid.Empty ? (Guid?)tgId : null;
            if (!storePricesIncludeTax && targetPricesIncludeTax)
            {
                destinationTaxRate = taxService != null && taxGroupId.HasValue && !string.IsNullOrWhiteSpace(destinationCountryCode)
                    ? await taxService.GetApplicableRateAsync(taxGroupId.Value, destinationCountryCode, destinationRegionCode, ct)
                    : lineItem.TaxRate;
            }
            else if (storePricesIncludeTax && !targetPricesIncludeTax)
            {
                homeTaxRate = taxService != null && taxGroupId.HasValue && !string.IsNullOrWhiteSpace(homeTaxCountryCode)
                    ? await taxService.GetApplicableRateAsync(taxGroupId.Value, homeTaxCountryCode, null, ct)
                    : lineItem.TaxRate;
            }
        }

        var storeTaxAdjustedRate = SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
            baseExchangeRateFromStore: 1m,
            storePricesIncludeTax,
            targetPricesIncludeTax,
            destinationTaxRate,
            homeTaxRate);

        var trialDays = lineItem.GetSubscriptionTrialDays();
        var baseStoreUnitPrice = lineItem.Amount;
        var (upfrontStore, recurringStore, _) = SellingPlanPricingHelper.ComputePrices(
            baseStoreUnitPrice,
            discountType,
            discountValue,
            trialDays,
            isZeroUpfront,
            storeCurrency,
            currencyService,
            exchangeRateFromStore: storeTaxAdjustedRate);

        if (upfrontStore < baseStoreUnitPrice)
        {
            lineItem.OriginalAmount = baseStoreUnitPrice;
        }

        lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringUnitAmount] = recurringStore;
        lineItem.Amount = upfrontStore;

        if (lineItem.PresentmentUnitPriceOverride.HasValue)
        {
            var storeToPresentment = 1m;
            var fxUnavailable = false;
            if (!string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
            {
                var rate = presentmentToStoreRate ?? (exchangeRateCache != null
                    ? await exchangeRateCache.GetRateAsync(targetCurrency, storeCurrency, ct)
                    : null);
                if (rate is > 0m)
                {
                    storeToPresentment = 1m / rate.Value;
                }
                else if (discountType is SellingPlanDiscountType.FixedAmount or SellingPlanDiscountType.FixedPrice)
                {
                    fxUnavailable = true;
                }
            }

            if (fxUnavailable)
            {
                lineItem.PresentmentUnitPriceOverride = null;
                lineItem.PriceListId = null;
                lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount);
            }
            else
            {
                var presentmentTaxAdjustedRate = SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
                    baseExchangeRateFromStore: storeToPresentment,
                    storePricesIncludeTax,
                    targetPricesIncludeTax,
                    destinationTaxRate,
                    homeTaxRate);

                var (upfrontPresentment, recurringPresentment, _) = SellingPlanPricingHelper.ComputePrices(
                    lineItem.PresentmentUnitPriceOverride.Value,
                    discountType,
                    discountValue,
                    trialDays,
                    isZeroUpfront,
                    targetCurrency,
                    currencyService,
                    exchangeRateFromStore: presentmentTaxAdjustedRate);

                lineItem.ExtendedData[Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount] = recurringPresentment;
                lineItem.PresentmentUnitPriceOverride = upfrontPresentment;
            }
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRecurringPresentmentUnitAmount);
        }
    }
}
