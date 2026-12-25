using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Reserves what <see cref="UnreservedStock"/> says an order still lacks, from items nobody else has reserved.
/// </summary>
internal sealed class OrderStockReserver(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher? notificationPublisher,
    ILogger logger)
{
    private const int MaxAttempts = 3;

    private readonly InventoryMovementFactory _movementFactory = new();

    /// <summary>
    /// Reserves all of it or nothing. The stock is checked again under the stock and row locks, and the reservation is
    /// saved together with the order's own record of it. Call it outside a scope.
    /// </summary>
    /// <returns>Whether everything the order needs is reserved now.</returns>
    public async Task<bool> TryReserveAsync(Guid orderId, CancellationToken cancellationToken)
    {
        Guid warehouseId;
        Dictionary<Guid, int> needed;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (warehouseId, needed) = await readScope.ExecuteWithContextAsync(async db =>
            {
                var order = await LoadOrderAsync(db.Orders.AsNoTracking(), orderId, cancellationToken);
                return order == null
                    ? (Guid.Empty, [])
                    : (order.WarehouseId, (await OrderStock.GetNeedsAsync(db, order, cancellationToken)).Unreserved);
            });
            readScope.Complete();
        }

        foreach (var (productId, quantity) in needed)
        {
            if (notificationPublisher != null &&
                await notificationPublisher.PublishCancelableAsync(
                    new StockReservingNotification(productId, warehouseId, quantity), cancellationToken))
            {
                return false;
            }
        }

        IReadOnlyList<ProductWarehouse> reserved = [];
        var stockLocks = InventoryService.GetSortedStockLocks(needed.Keys, warehouseId);
        var acquired = 0;
        try
        {
            foreach (var stockLock in stockLocks)
            {
                await stockLock.WaitAsync(cancellationToken);
                acquired++;
            }

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    var result = await scope.ExecuteWriteWithContextAsync(db =>
                        ReserveAsync(db, orderId, needed, cancellationToken));
                    scope.Complete();
                    if (result == null)
                    {
                        return false;
                    }

                    reserved = result;
                    break;
                }
                catch (DbUpdateConcurrencyException ex) when (attempt < MaxAttempts)
                {
                    logger.LogDebug(ex, "The stock changed while it was reserved for order {OrderId}. Trying again.", orderId);
                }
            }
        }
        catch (DbUpdateConcurrencyException ex)
        {
            logger.LogWarning(ex, "Could not reserve stock for waiting order {OrderId} because it kept changing.", orderId);
            return false;
        }
        finally
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                stockLocks[i].Release();
            }
        }

        if (notificationPublisher != null)
        {
            foreach (var row in reserved)
            {
                await notificationPublisher.PublishAsync(
                    new StockReservedNotification(row.ProductId, warehouseId, needed[row.ProductId], OrderStock.GetFree(row)),
                    CancellationToken.None);
            }
        }

        return true;
    }

    /// <returns>The changed stock, or null when nothing was reserved.</returns>
    private async Task<IReadOnlyList<ProductWarehouse>?> ReserveAsync(
        MerchelloDbContext db,
        Guid orderId,
        Dictionary<Guid, int> expectedNeeds,
        CancellationToken cancellationToken)
    {
        await OrderRowLock.AcquireAsync(db, orderId, cancellationToken);
        var order = await LoadOrderAsync(db.Orders, orderId, cancellationToken);
        if (order == null || order.Status == OrderStatus.Cancelled)
        {
            return null;
        }

        // The locks fit what the order needed a moment ago. If an edit changed that, the next try looks again.
        var needed = (await OrderStock.GetNeedsAsync(db, order, cancellationToken)).Unreserved;
        if (needed.Count != expectedNeeds.Count || needed.Any(item => expectedNeeds.GetValueOrDefault(item.Key) != item.Value))
        {
            return null;
        }

        var reserved = await InventoryService.ReserveFreeStockAsync(
            db, _movementFactory, orderId, order.WarehouseId, needed, cancellationToken);
        if (reserved == null)
        {
            return null;
        }

        UnreservedStock.Set(order, []);
        order.DateUpdated = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return reserved;
    }

    private static Task<Order?> LoadOrderAsync(IQueryable<Order> orders, Guid orderId, CancellationToken cancellationToken) =>
        orders
            .Include(o => o.LineItems)
            .Include(o => o.Shipments)
            .AsSplitQuery()
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
}
