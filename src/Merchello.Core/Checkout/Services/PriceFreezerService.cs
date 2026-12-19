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
    ICheckoutMemberService? checkoutMemberService = null) : IPriceFreezerService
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
        var resolvedResults = new List<ResolvedProductPrice>();

        foreach (var item in itemsToThaw)
        {
            if (item.ProductId.HasValue && livePrices.TryGetValue(item.ProductId.Value, out var live))
            {
                item.Amount = live.Price;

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

                    if (resolved.IsFixedPresentmentOverride &&
                        string.Equals(resolved.CurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                        {
                            item.PresentmentUnitPriceOverride = resolved.UnitPrice;
                            item.PriceListId = resolved.PriceListId;
                            item.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = targetCurrency;
                            item.Amount = resolved.UnitPrice;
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
                            }
                            else
                            {
                                // FX unavailable: do not leave a foreign fixed override paired with unconverted live store price.
                                item.PresentmentUnitPriceOverride = null;
                                item.PriceListId = null;
                                item.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                            }
                        }
                        else
                        {
                            item.PresentmentUnitPriceOverride = null;
                            item.PriceListId = null;
                            item.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                        }
                    }
                    else
                    {
                        item.PresentmentUnitPriceOverride = null;
                        item.PriceListId = null;
                        item.ExtendedData.Remove(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency);
                    }
                }
            }

            item.FrozenUnitPrice = null;
            item.PriceFrozenAtUtc = null;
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
}
