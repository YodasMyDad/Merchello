using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Default implementation of <see cref="IPriceFreezerService"/> managing frozen basket line item prices.
/// </summary>
public class PriceFreezerService(
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IPriceFreezerService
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

        Dictionary<Guid, decimal> livePrices = [];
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
                livePrices = await scope.ExecuteWithContextAsync(async db =>
                    await db.Products
                        .AsNoTracking()
                        .Where(p => productIds.Contains(p.Id))
                        .ToDictionaryAsync(p => p.Id, p => p.OnSale && p.PreviousPrice.HasValue ? p.Price : p.Price, cancellationToken));
                scope.Complete();
            }
        }

        foreach (var item in itemsToThaw)
        {
            if (item.ProductId.HasValue && livePrices.TryGetValue(item.ProductId.Value, out var livePrice))
            {
                item.Amount = livePrice;
            }

            item.FrozenUnitPrice = null;
            item.PriceFrozenAtUtc = null;
            item.DateUpdated = now;
        }

        return itemsToThaw.Count;
    }
}
