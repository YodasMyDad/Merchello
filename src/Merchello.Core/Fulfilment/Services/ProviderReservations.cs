using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Shared.Providers;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// What the orders at one fulfilment provider account have reserved. The provider reports what is free after the orders it
/// knows, so this must be added back to its number to get the stock.
/// </summary>
/// <remarks>
/// Orders come and go while the provider's stock list is read, and the list does not say which orders it counted. So the
/// orders that were there before the read are certainly in it, and the ones that came or were cancelled since may be.
/// An order whose submission is still running does not count. The next sync puts that right.
/// </remarks>
internal sealed class ProviderReservations(IReadOnlyCollection<Guid> configurationIds, IReadOnlySet<Guid> orderIdsBeforeRead)
{
    private const int BatchSize = 500;

    /// <summary>
    /// The configuration rows that use the same account as this one. A store row without an account of its own sends its
    /// orders to the global account.
    /// </summary>
    public static async Task<List<Guid>> GetConfigurationIdsAsync(
        MerchelloDbContext db,
        Guid configurationId,
        string providerKey,
        ProviderRowWriter rowWriter,
        CancellationToken ct)
    {
        var normalizedKey = providerKey.ToLowerInvariant();
        var rows = await db.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .AsNoTracking()
            .Where(c => c.ProviderKey.ToLower() == normalizedKey)
            .ToListAsync(ct);
        var sharedIds = rows
            .Where(row => !row.StoreId.HasValue || !rowWriter.HasOwnAccount(row))
            .Select(row => row.Id)
            .ToList();
        return sharedIds.Contains(configurationId) ? sharedIds : [configurationId];
    }

    /// <summary>
    /// Call this before the provider's stock list is read.
    /// </summary>
    public static async Task<ProviderReservations> StartAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> configurationIds,
        CancellationToken ct) =>
        new(configurationIds, await OrderStock.GetOrdersAtProvider(db, configurationIds).Select(o => o.Id).ToHashSetAsync(ct));

    /// <summary>
    /// Call this after the list was read, outside a write scope: with many open orders it takes a while.
    /// </summary>
    /// <param name="onlyProductId">Read one product again, because its stock record changed in the meantime.</param>
    public async Task<ProviderReservedStock> LoadAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> productIds,
        Guid? onlyProductId,
        CancellationToken ct)
    {
        // First the versions: whoever changes a reservation after this also changes the version.
        Dictionary<(Guid ProductId, Guid WarehouseId), byte[]?> versions = [];
        foreach (var batch in (onlyProductId.HasValue ? [onlyProductId.Value] : productIds).Chunk(BatchSize))
        {
            foreach (var row in await db.ProductWarehouses
                         .AsNoTracking()
                         .Where(pw => batch.Contains(pw.ProductId))
                         .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.RowVersion })
                         .ToListAsync(ct))
            {
                versions[(row.ProductId, row.WarehouseId)] = row.RowVersion;
            }
        }

        var reserved = await OrderStock.GetReservedAtProviderAsync(
            db,
            OrderStock.GetOrdersAtProvider(db, configurationIds),
            onlyProductId,
            ct);
        Dictionary<(Guid ProductId, Guid WarehouseId), (int Certain, int Uncertain)> totals = [];
        foreach (var item in reserved)
        {
            Add(totals, item, isCertain: orderIdsBeforeRead.Contains(item.OrderId));
        }

        foreach (var batch in orderIdsBeforeRead.Chunk(BatchSize))
        {
            foreach (var item in await OrderStock.GetCancelledGoodsAsync(db, batch, onlyProductId, ct))
            {
                Add(totals, item, isCertain: false);
            }
        }

        return new ProviderReservedStock(versions, totals);
    }

    private static void Add(
        Dictionary<(Guid ProductId, Guid WarehouseId), (int Certain, int Uncertain)> totals,
        OrderReservation item,
        bool isCertain)
    {
        var key = (item.ProductId, item.WarehouseId);
        var (certain, uncertain) = totals.GetValueOrDefault(key);
        totals[key] = isCertain ? (certain + item.Quantity, uncertain) : (certain, uncertain + item.Quantity);
    }
}
