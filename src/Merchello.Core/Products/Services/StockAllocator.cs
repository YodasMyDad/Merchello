using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Takes several items from stock at once, all of them or none, also when some of them have no reservation.
/// </summary>
internal sealed class StockAllocator(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher notificationPublisher,
    InventoryMovementFactory movementFactory)
{
    private const int MaxAttempts = 5;

    /// <returns>The result, and the changed stock with how many left of each.</returns>
    public async Task<(CrudResult<bool> Result, IReadOnlyList<(ProductWarehouse Stock, int Quantity)> Changes)> AllocateAsync(
        AllocateStockParameters parameters,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<bool>();
        if (parameters.Items.Count == 0 ||
            parameters.Items.Any(item => item.Quantity <= 0 || item.UnreservedQuantity < 0 || item.UnreservedQuantity > item.Quantity))
        {
            result.AddErrorMessage("Quantity must be greater than zero");
            return (result, []);
        }

        Dictionary<Guid, (int Quantity, int Unreserved)> needed = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                foreach (var item in parameters.Items)
                {
                    var parts = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, item.ProductId, cancellationToken);
                    foreach (var (productId, perUnit) in parts.Count > 0
                                 ? parts.Select(part => (part.ComponentProductId, part.Quantity))
                                 : [(item.ProductId, 1)])
                    {
                        var (quantity, unreserved) = needed.GetValueOrDefault(productId);
                        needed[productId] = (quantity + item.Quantity * perUnit, unreserved + item.UnreservedQuantity * perUnit);
                    }
                }

                return true;
            });
            scope.Complete();
        }

        foreach (var (productId, (quantity, _)) in needed)
        {
            var allocating = new StockAllocatingNotification(productId, parameters.WarehouseId, quantity);
            if (await notificationPublisher.PublishCancelableAsync(allocating, cancellationToken))
            {
                result.AddErrorMessage(allocating.CancelReason ?? "Stock allocation was cancelled.");
                return (result, []);
            }
        }

        IReadOnlyList<(ProductWarehouse Stock, int Quantity)> changes = [];
        string? error = null;
        var stockLocks = InventoryService.GetSortedStockLocks(needed.Keys, parameters.WarehouseId);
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
                    (changes, error) = await scope.ExecuteWriteWithContextAsync(db =>
                        AllocateAsync(db, parameters.WarehouseId, needed, cancellationToken));
                    scope.Complete();
                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
                {
                    await Task.Delay(10 * attempt, cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    error = "Stock was updated concurrently. Please retry.";
                    break;
                }
            }
        }
        finally
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                stockLocks[i].Release();
            }
        }

        if (error != null)
        {
            result.AddErrorMessage(error);
            return (result, []);
        }

        result.ResultObject = true;
        return (result, changes);
    }

    private async Task<(IReadOnlyList<(ProductWarehouse Stock, int Quantity)> Changes, string? Error)> AllocateAsync(
        MerchelloDbContext db,
        Guid warehouseId,
        Dictionary<Guid, (int Quantity, int Unreserved)> needed,
        CancellationToken cancellationToken)
    {
        var productIds = needed.Keys.ToList();
        var stock = await db.ProductWarehouses
            .Include(pw => pw.Product)
            .Where(pw => pw.WarehouseId == warehouseId && productIds.Contains(pw.ProductId))
            .ToDictionaryAsync(pw => pw.ProductId, cancellationToken);
        foreach (var (productId, (quantity, unreserved)) in needed)
        {
            if (!stock.TryGetValue(productId, out var row))
            {
                return ([], $"Product {productId} not found in warehouse {warehouseId}");
            }

            if (row.TrackStock && row.Stock < quantity)
            {
                return ([], $"Insufficient stock to allocate product {productId} from warehouse {warehouseId}. Stock: {row.Stock}, Requested: {quantity}.");
            }

            if (row.TrackStock && unreserved > 0 && InventoryService.GetReservableQuantity(row) < unreserved)
            {
                return ([], $"Insufficient stock to allocate product {productId} from warehouse {warehouseId}: the rest is reserved for other orders.");
            }
        }

        List<(ProductWarehouse Stock, int Quantity)> changes = [];
        foreach (var row in stock.Values.Where(row => row.TrackStock))
        {
            var (quantity, unreserved) = needed[row.ProductId];
            var (stockBefore, reservedBefore) = (row.Stock, row.ReservedStock);
            InventoryService.Take(row, quantity, unreserved);
            db.InventoryMovements.Add(movementFactory.Create(
                row.ProductId,
                warehouseId,
                InventoryMovementType.Allocated,
                stockBefore: stockBefore,
                stockAfter: row.Stock,
                reservedBefore: reservedBefore,
                reservedAfter: row.ReservedStock,
                reason: "Order shipment stock allocation",
                actorName: "System"));
            changes.Add((row, quantity));
        }

        await db.SaveChangesAsync(cancellationToken);
        return (changes, null);
    }
}
