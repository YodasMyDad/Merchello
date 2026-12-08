using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Default implementation of <see cref="IPriceFreezerService"/> managing frozen basket line item prices.
/// </summary>
public class PriceFreezerService(
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null,
    IPriceResolutionService? priceResolutionService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : IPriceFreezerService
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
                        .Select(p => new { p.Id, p.Price, p.PreviousPrice })
                        .ToListAsync(cancellationToken));
                scope.Complete();

                livePrices = rows.ToDictionary(p => p.Id, p => (p.Price, p.PreviousPrice));
            }
        }

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var storeCurrency = runtime?.Merchello.StoreCurrencyCode ?? parameters.Basket.Currency ?? "USD";
        var targetCurrency = string.IsNullOrWhiteSpace(parameters.Basket.Currency)
            ? storeCurrency
            : parameters.Basket.Currency;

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
                        StorePricesIncludeTax = parameters.Basket.PricesIncludeTax
                    }, cancellationToken);

                    if (resolved.IsFixedPresentmentOverride &&
                        string.Equals(resolved.CurrencyCode, targetCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        item.PresentmentUnitPriceOverride = resolved.UnitPrice;
                        item.PriceListId = resolved.PriceListId;
                        if (string.Equals(storeCurrency, targetCurrency, StringComparison.OrdinalIgnoreCase))
                        {
                            item.Amount = resolved.UnitPrice;
                        }
                    }
                    else
                    {
                        item.PresentmentUnitPriceOverride = null;
                        item.PriceListId = null;
                    }
                }
            }

            item.FrozenUnitPrice = null;
            item.PriceFrozenAtUtc = null;
            item.DateUpdated = now;
        }

        return itemsToThaw.Count;
    }
}
