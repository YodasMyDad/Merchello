using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public class InventoryService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher notificationPublisher,
    IProductService productService,
    ILogger<InventoryService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    InventoryMovementFactory? inventoryMovementFactory = null) : IInventoryService
{
    private const int MaxRetryAttempts = 5;
    private readonly InventoryMovementFactory _movementFactory = inventoryMovementFactory ?? new InventoryMovementFactory();

    private static readonly SemaphoreSlim[] StockLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static int GetStockLockIndex(Guid productId, Guid warehouseId) =>
        (HashCode.Combine(productId, warehouseId) & int.MaxValue) % StockLocks.Length;

    internal static SemaphoreSlim GetStockLock(Guid productId, Guid warehouseId) =>
        StockLocks[GetStockLockIndex(productId, warehouseId)];

    internal static List<SemaphoreSlim> GetSortedStockLocks(IEnumerable<Guid> productIds, Guid warehouseId) =>
        productIds
            .Select(pid => GetStockLockIndex(pid, warehouseId))
            .Distinct()
            .OrderBy(idx => idx)
            .Select(idx => StockLocks[idx])
            .ToList();

    internal static List<SemaphoreSlim> GetSortedStockLocks(IEnumerable<(Guid ProductId, Guid WarehouseId)> keys) =>
        keys
            .Select(k => GetStockLockIndex(k.ProductId, k.WarehouseId))
            .Distinct()
            .OrderBy(idx => idx)
            .Select(idx => StockLocks[idx])
            .ToList();

    private enum BundleStockAction
    {
        Reserve,
        Release,
        Allocate,
        Reverse,
        RestoreToReservation
    }

    private async Task<List<ProductBundleComponent>> TryGetExplodedBundleComponentsAsync(
        Guid productId,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var comps = await scope.ExecuteWithContextAsync(async db =>
            await ResolveExplodedBundleComponentsInDbAsync(db, productId, ct));
        scope.Complete();
        return comps ?? [];
    }

    internal static async Task<List<ProductBundleComponent>> ResolveExplodedBundleComponentsInDbAsync(
        MerchelloDbContext db,
        Guid productId,
        CancellationToken ct)
    {
        var root = await db.Products
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == productId, ct);

        if (root is not { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents })
        {
            return [];
        }

        // Delegate to ProductBundleService's memoized cycle-safe DAG resolution (checked math, explicit cycle rejection,
        // and zero silent 256-node truncation on diamond sub-bundle DAGs).
        var leafTotals = await BundlePhysicalParts.LoadAsync(db, productId, ct);

        return leafTotals
            .OrderBy(kvp => kvp.Key)
            .Select(kvp => new ProductBundleComponent
            {
                BundleProductId = productId,
                ComponentProductId = kvp.Key,
                Quantity = kvp.Value
            })
            .ToList();
    }

    /// <summary>
    /// Reserves items nobody else has reserved, all of them or none, never from backorder capacity. The caller holds the
    /// stock locks, runs this in its write scope and saves it together with its own change.
    /// </summary>
    /// <returns>The changed stock, or null when it is not enough.</returns>
    internal static async Task<IReadOnlyList<ProductWarehouse>?> ReserveFreeStockAsync(
        MerchelloDbContext db,
        InventoryMovementFactory movementFactory,
        Guid orderId,
        Guid warehouseId,
        IReadOnlyDictionary<Guid, int> needed,
        CancellationToken cancellationToken)
    {
        var productIds = needed.Keys.ToList();
        var stock = await db.ProductWarehouses
            .Where(pw => pw.WarehouseId == warehouseId && productIds.Contains(pw.ProductId))
            .ToDictionaryAsync(pw => pw.ProductId, cancellationToken);
        if (!OrderStock.CanReserve(needed, stock))
        {
            return null;
        }

        var reserved = stock.Values.Where(pw => pw.TrackStock).ToList();
        foreach (var row in reserved)
        {
            var reservedBefore = row.ReservedStock;
            row.ReservedStock += needed[row.ProductId];
            db.InventoryMovements.Add(movementFactory.Create(
                row.ProductId,
                warehouseId,
                InventoryMovementType.Reserved,
                stockBefore: row.Stock,
                stockAfter: row.Stock,
                reservedBefore: reservedBefore,
                reservedAfter: row.ReservedStock,
                reason: "Stock reserved for a waiting order",
                referenceId: orderId,
                referenceType: "Order",
                actorName: "System"));
        }

        return reserved;
    }

    /// <summary>
    /// Takes items from stock. Only those that were reserved also end a reservation.
    /// </summary>
    internal static void Take(ProductWarehouse stock, int quantity, int unreserved)
    {
        stock.Stock -= quantity;
        stock.ReservedStock = Math.Max(0, stock.ReservedStock - (quantity - unreserved));
    }

    internal static long GetReservableQuantity(ProductWarehouse pw)
    {
        if (!pw.TrackStock)
        {
            return long.MaxValue;
        }

        if (!pw.AllowBackorder)
        {
            return (long)pw.Stock - pw.ReservedStock;
        }

        if (!pw.BackorderLimit.HasValue)
        {
            return long.MaxValue;
        }

        return (long)pw.Stock + pw.BackorderLimit.Value - pw.ReservedStock;
    }

    /// <summary>
    /// Puts shipped items back into stock, with the same rules as <see cref="ReverseAllocationAsync"/>. The caller holds
    /// the stock locks, runs this in its write scope, saves it together with its own change and then publishes the
    /// notifications.
    /// </summary>
    /// <returns>
    /// The notifications to publish, none when the stock is not tracked. Null when the product, or a part of the bundle,
    /// is no longer in the warehouse: then nothing was changed.
    /// </returns>
    /// <param name="parts">What one unit consists of, when it was sold with other parts than the bundle has now.</param>
    internal static async Task<IReadOnlyList<StockAdjustedNotification>?> ReverseAllocationInScopeAsync(
        MerchelloDbContext db,
        InventoryMovementFactory movementFactory,
        Guid productId,
        Guid warehouseId,
        int quantity,
        CancellationToken cancellationToken,
        IReadOnlyList<(Guid ProductId, int PerUnit)>? parts = null)
    {
        parts ??= (await ResolveExplodedBundleComponentsInDbAsync(db, productId, cancellationToken))
            .Select(component => (component.ComponentProductId, component.Quantity))
            .DefaultIfEmpty((productId, 1))
            .ToList();
        var isBundle = parts.Any(part => part.ProductId != productId);
        var needed = parts.ToDictionary(part => part.ProductId, part => part.PerUnit * quantity);
        var productIds = needed.Keys.ToList();
        var stock = await db.ProductWarehouses
            .Where(pw => pw.WarehouseId == warehouseId && productIds.Contains(pw.ProductId))
            .ToListAsync(cancellationToken);
        if (stock.Count != needed.Count)
        {
            return null;
        }

        List<StockAdjustedNotification> adjustments = [];
        foreach (var row in stock.Where(pw => pw.TrackStock))
        {
            var stockBefore = row.Stock;
            row.Stock += needed[row.ProductId];
            db.InventoryMovements.Add(movementFactory.Create(
                row.ProductId,
                warehouseId,
                InventoryMovementType.AllocationReversed,
                stockBefore: stockBefore,
                stockAfter: row.Stock,
                reservedBefore: row.ReservedStock,
                reservedAfter: row.ReservedStock,
                reason: isBundle ? $"Bundle ({productId}) component reversal" : "Shipment reversal/return",
                referenceId: isBundle ? productId : null,
                referenceType: isBundle ? "BundleLineItem" : null,
                actorName: "System"));
            adjustments.Add(new StockAdjustedNotification(
                row.ProductId,
                warehouseId,
                stockBefore,
                row.Stock,
                isBundle ? "Bundle shipment reversal/return" : "Shipment reversal/return"));
        }

        return adjustments;
    }

    private async Task<(CrudResult<bool> Result, bool IsBackordered, bool IsStockShort)> ExecuteAtomicBundleStockOperationAsync(
        Guid bundleProductId,
        List<ProductBundleComponent> components,
        Guid warehouseId,
        int bundleQuantity,
        BundleStockAction action,
        Guid? referenceLineItemId,
        CancellationToken ct)
    {
        var result = new CrudResult<bool>();
        var anyBackordered = false;
        var isStockShort = false;

        // Publish cancelable "Before" notifications for each component before acquiring locks / opening DB transaction
        foreach (var comp in components)
        {
            var reqQty = comp.Quantity * bundleQuantity;
            switch (action)
            {
                case BundleStockAction.Reserve:
                {
                    var n = new StockReservingNotification(comp.ComponentProductId, warehouseId, reqQty);
                    if (await notificationPublisher.PublishCancelableAsync(n, ct))
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = n.CancelReason ?? "Stock reservation was cancelled.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return (result, false, false);
                    }
                    break;
                }
                case BundleStockAction.Release:
                {
                    var n = new StockReleasingNotification(comp.ComponentProductId, warehouseId, reqQty);
                    if (await notificationPublisher.PublishCancelableAsync(n, ct))
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = n.CancelReason ?? "Stock release was cancelled.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return (result, false, false);
                    }
                    break;
                }
                case BundleStockAction.Allocate:
                {
                    var n = new StockAllocatingNotification(comp.ComponentProductId, warehouseId, reqQty);
                    if (await notificationPublisher.PublishCancelableAsync(n, ct))
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = n.CancelReason ?? "Stock allocation was cancelled.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return (result, false, false);
                    }
                    break;
                }
            }
        }

        var locks = GetSortedStockLocks(components.Select(c => c.ComponentProductId), warehouseId);
        var acquired = 0;
        List<(Guid ComponentProductId, int RequestedQty, int StockBefore, int StockAfter, int RemainingAvailable, int? ReorderPoint, string? ProductName)> mutatedComponents = [];

        try
        {
            foreach (var sem in locks)
            {
                await sem.WaitAsync(ct);
                acquired++;
            }

            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                mutatedComponents.Clear();
                anyBackordered = false;
                try
                {
                    var committed = false;
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        committed = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            var compIds = components.Select(c => c.ComponentProductId).Distinct().ToList();
                            var warehousesByProduct = await db.ProductWarehouses
                                .Include(pw => pw.Product)
                                .Where(pw => pw.WarehouseId == warehouseId && compIds.Contains(pw.ProductId))
                                .ToDictionaryAsync(pw => pw.ProductId, ct);

                            // Pre-validate EVERY component before mutating ANY component (strict atomicity!)
                            foreach (var comp in components)
                            {
                                var requiredQty = comp.Quantity * bundleQuantity;
                                if (!warehousesByProduct.TryGetValue(comp.ComponentProductId, out var pw))
                                {
                                    result.Messages.Add(new ResultMessage
                                    {
                                        Message = $"Bundle component {comp.ComponentProductId} not found in warehouse {warehouseId}.",
                                        ResultMessageType = ResultMessageType.Error
                                    });
                                    return false;
                                }

                                if (!pw.TrackStock) continue;

                                if (action == BundleStockAction.Reserve)
                                {
                                    var reservable = GetReservableQuantity(pw);
                                    if (reservable < requiredQty)
                                    {
                                        isStockShort = true;
                                        var availableDisplay = Math.Max(0L, reservable);
                                        result.Messages.Add(new ResultMessage
                                        {
                                            Message = $"Insufficient bundle component stock for {comp.ComponentProductId}. Available: {availableDisplay}, Requested: {requiredQty}.",
                                            ResultMessageType = ResultMessageType.Error
                                        });
                                        return false;
                                    }
                                }
                                else if (action == BundleStockAction.Allocate && pw.Stock < requiredQty)
                                {
                                    result.Messages.Add(new ResultMessage
                                    {
                                        Message = $"Insufficient bundle component stock to allocate {comp.ComponentProductId}. Stock: {pw.Stock}, Requested: {requiredQty}.",
                                        ResultMessageType = ResultMessageType.Error
                                    });
                                    return false;
                                }
                            }

                            var refId = referenceLineItemId ?? bundleProductId;
                            foreach (var comp in components)
                            {
                                var pw = warehousesByProduct[comp.ComponentProductId];
                                if (!pw.TrackStock) continue;

                                var reqQty = comp.Quantity * bundleQuantity;
                                var stockBefore = pw.Stock;
                                var reservedBefore = pw.ReservedStock;
                                InventoryMovementType movementType;
                                string reason;

                                switch (action)
                                {
                                    case BundleStockAction.Reserve:
                                        pw.ReservedStock += reqQty;
                                        if (pw.ReservedStock > pw.Stock)
                                        {
                                            anyBackordered = true;
                                        }
                                        movementType = InventoryMovementType.Reserved;
                                        reason = pw.ReservedStock > pw.Stock
                                            ? $"Bundle ({bundleProductId}) component backorder reservation"
                                            : $"Bundle ({bundleProductId}) component reservation";
                                        break;
                                    case BundleStockAction.Release:
                                        pw.ReservedStock = Math.Max(0, pw.ReservedStock - reqQty);
                                        movementType = InventoryMovementType.ReservationReleased;
                                        reason = $"Bundle ({bundleProductId}) component release";
                                        break;
                                    case BundleStockAction.Allocate:
                                        pw.Stock -= reqQty;
                                        pw.ReservedStock = Math.Max(0, pw.ReservedStock - reqQty);
                                        movementType = InventoryMovementType.Allocated;
                                        reason = $"Bundle ({bundleProductId}) component shipment allocation";
                                        break;
                                    case BundleStockAction.Reverse:
                                        pw.Stock += reqQty;
                                        movementType = InventoryMovementType.AllocationReversed;
                                        reason = $"Bundle ({bundleProductId}) component reversal";
                                        break;
                                    case BundleStockAction.RestoreToReservation:
                                        pw.Stock += reqQty;
                                        pw.ReservedStock += reqQty;
                                        movementType = InventoryMovementType.AllocationRestoredToReservation;
                                        reason = $"Bundle ({bundleProductId}) component restored to reservation";
                                        break;
                                    default:
                                        return false;
                                }

                                mutatedComponents.Add((
                                    comp.ComponentProductId,
                                    reqQty,
                                    stockBefore,
                                    pw.Stock,
                                    Math.Max(0, pw.Stock - pw.ReservedStock),
                                    pw.ReorderPoint,
                                    pw.Product?.Name));

                                db.InventoryMovements.Add(_movementFactory.Create(
                                    comp.ComponentProductId,
                                    warehouseId,
                                    movementType,
                                    stockBefore: stockBefore,
                                    stockAfter: pw.Stock,
                                    reservedBefore: reservedBefore,
                                    reservedAfter: pw.ReservedStock,
                                    reason: reason,
                                    referenceId: refId,
                                    referenceType: "BundleLineItem",
                                    actorName: "System"));
                            }

                            await db.SaveChangesAsync(ct);
                            result.ResultObject = true;
                            return true;
                        });

                        if (committed)
                        {
                            scope.Complete();
                        }
                    }

                    break;
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (attempt < MaxRetryAttempts)
                    {
                        await Task.Delay(10 * attempt, ct);
                        continue;
                    }

                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Stock was updated concurrently while updating bundle components. Please retry.",
                        ResultMessageType = ResultMessageType.Error
                    });
                    result.ResultObject = false;
                    return (result, false, false);
                }
            }
        }
        finally
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                locks[i].Release();
            }
        }

        // Publish "After" notifications and ensure default variant availability outside stock locks & scope
        if (result.ResultObject)
        {
            foreach (var comp in mutatedComponents)
            {
                await AfterCommitAsync(() => action switch
                {
                    BundleStockAction.Reserve => notificationPublisher.PublishAsync(
                        new StockReservedNotification(comp.ComponentProductId, warehouseId, comp.RequestedQty, comp.RemainingAvailable),
                        CancellationToken.None),
                    BundleStockAction.Release => notificationPublisher.PublishAsync(
                        new StockReleasedNotification(comp.ComponentProductId, warehouseId, comp.RequestedQty),
                        CancellationToken.None),
                    BundleStockAction.Allocate => FollowUpAllocationAsync(
                        comp.ComponentProductId, warehouseId, comp.RequestedQty, comp.StockAfter, comp.ReorderPoint, comp.ProductName),
                    BundleStockAction.Reverse => notificationPublisher.PublishAsync(
                        new StockAdjustedNotification(comp.ComponentProductId, warehouseId, comp.StockBefore, comp.StockAfter, "Bundle shipment reversal/return"),
                        CancellationToken.None),
                    BundleStockAction.RestoreToReservation => notificationPublisher.PublishAsync(
                        new StockAdjustedNotification(comp.ComponentProductId, warehouseId, comp.StockBefore, comp.StockAfter, "Bundle shipment cancelled/deleted - returned to reserved stock"),
                        CancellationToken.None),
                    _ => Task.CompletedTask
                });
            }
        }

        return (result, anyBackordered, isStockShort);
    }

    /// <summary>
    /// Runs what follows a stock change that is already saved. A failure here must not reach the caller: it would
    /// take the change for not made and make it again.
    /// </summary>
    private async Task AfterCommitAsync(Func<Task> followUp)
    {
        try
        {
            await followUp();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The stock change was saved, but the work that follows it failed.");
        }
    }

    /// <summary>
    /// Announces taken stock, warns when little is left, and moves the default variant when nothing is left.
    /// </summary>
    private async Task FollowUpAllocationAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        int remainingStock,
        int? reorderPoint,
        string? productName)
    {
        await notificationPublisher.PublishAsync(
            new StockAllocatedNotification(productId, warehouseId, quantity, remainingStock),
            CancellationToken.None);

        await AfterCommitAsync(() => WarnWhenLowAsync(productId, warehouseId, remainingStock, reorderPoint, productName));

        if (remainingStock == 0)
        {
            var product = await GetProductByIdAsync(productId, CancellationToken.None);
            if (product?.Default == true)
            {
                await productService.EnsureDefaultVariantIsAvailableAsync(product.ProductRootId, CancellationToken.None);
            }
        }
    }

    private async Task WarnWhenLowAsync(Guid productId, Guid warehouseId, int remainingStock, int? reorderPoint, string? productName)
    {
        // Without a reorder point of its own the product follows the store's low stock threshold.
        var effectiveReorderPoint = reorderPoint;
        if (!effectiveReorderPoint.HasValue && storeSettingsService != null)
        {
            var storeThreshold = (await storeSettingsService.GetRuntimeSettingsAsync(CancellationToken.None))
                .Merchello.LowStockThreshold;
            if (storeThreshold > 0)
            {
                effectiveReorderPoint = storeThreshold;
            }
        }

        if (effectiveReorderPoint.HasValue &&
            remainingStock <= effectiveReorderPoint.Value &&
            await IsWatchedForLowStockAsync(productId, warehouseId))
        {
            await notificationPublisher.PublishAsync(
                new LowStockNotification(productId, warehouseId, productName, remainingStock, effectiveReorderPoint.Value),
                CancellationToken.None);
        }
    }

    private async Task<bool> IsWatchedForLowStockAsync(Guid productId, Guid warehouseId)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var isWatched = await scope.ExecuteWithContextAsync(db =>
            LowStockRule.IsWatchedAsync(db, productId, warehouseId, CancellationToken.None));
        scope.Complete();
        return isWatched;
    }

    public async Task<CrudResult<bool>> ReserveStockWithReferenceAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        Guid? referenceLineItemId = null,
        CancellationToken cancellationToken = default)
    {
        var detailed = await ReserveStockDetailedAsync(productId, warehouseId, quantity, referenceLineItemId, cancellationToken);
        var result = new CrudResult<bool> { ResultObject = detailed.ResultObject?.Reserved == true };
        result.Messages.AddRange(detailed.Messages);
        return result;
    }

    public Task<CrudResult<bool>> ReserveStockAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        CancellationToken cancellationToken = default) =>
        ReserveStockWithReferenceAsync(productId, warehouseId, quantity, null, cancellationToken);

    public async Task<CrudResult<StockReservationResult>> ReserveStockDetailedAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        Guid? referenceLineItemId = null,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<StockReservationResult>
        {
            ResultObject = new StockReservationResult(false, false, 0)
        };

        if (quantity <= 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Quantity must be greater than zero",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // P5.2: ExplodeComponents bundles reserve every component atomically
        var bundleComponents = await TryGetExplodedBundleComponentsAsync(productId, cancellationToken);
        if (bundleComponents.Count > 0)
        {
            var (bundleRes, isBundleBackordered, isBundleShort) = await ExecuteAtomicBundleStockOperationAsync(
                productId, bundleComponents, warehouseId, quantity, BundleStockAction.Reserve, referenceLineItemId, cancellationToken);
            result.Messages.AddRange(bundleRes.Messages);
            result.ResultObject = new StockReservationResult(bundleRes.ResultObject, isBundleBackordered, 0) { IsStockShort = isBundleShort };
            return result;
        }

        // Publish "Before" notification - handlers can cancel
        var reservingNotification = new StockReservingNotification(productId, warehouseId, quantity);
        if (await notificationPublisher.PublishCancelableAsync(reservingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = reservingNotification.CancelReason ?? "Stock reservation was cancelled.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Variables to capture remaining available stock & backorder state for notification/result
        var remainingAvailable = 0;
        var isBackordered = false;
        var isStockShort = false;
        var reservedOk = false;
        var stockMutated = false;

        var stockLock = GetStockLock(productId, warehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
            // Retry loop for concurrency conflicts (runs on a fresh EFCoreScope per attempt)
            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        stockMutated = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            var productWarehouse = await db.ProductWarehouses
                                .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

                            if (productWarehouse == null)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = $"Product {productId} not found in warehouse {warehouseId}",
                                    ResultMessageType = ResultMessageType.Error
                                });
                                return false;
                            }

                            // If stock tracking is disabled, reservation succeeds immediately
                            if (!productWarehouse.TrackStock)
                            {
                                logger.LogInformation("Stock reservation skipped for product {ProductId} in warehouse {WarehouseId} (TrackStock=false)",
                                    productId, warehouseId);
                                reservedOk = true;
                                isBackordered = false;
                                remainingAvailable = int.MaxValue;
                                return false;
                            }

                            // Check immediate stock or backorder capacity
                            var immediateAvailable = productWarehouse.Stock - productWarehouse.ReservedStock;
                            var reservable = GetReservableQuantity(productWarehouse);
                            if (reservable < quantity)
                            {
                                isStockShort = true;
                                var errorMessage = productWarehouse.AllowBackorder
                                    ? $"Backorder limit exceeded. Remaining capacity: {Math.Max(0L, reservable)}, Requested: {quantity}"
                                    : $"Insufficient stock. Available: {immediateAvailable}, Requested: {quantity}";
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = errorMessage,
                                    ResultMessageType = ResultMessageType.Error
                                });
                                return false;
                            }

                            // Reserve the stock (may push ReservedStock > Stock when AllowBackorder is true)
                            var reservedBefore = productWarehouse.ReservedStock;
                            productWarehouse.ReservedStock += quantity;
                            isBackordered = productWarehouse.ReservedStock > productWarehouse.Stock;
                            remainingAvailable = Math.Max(0, productWarehouse.Stock - productWarehouse.ReservedStock);

                            db.InventoryMovements.Add(_movementFactory.Create(
                                productId,
                                warehouseId,
                                InventoryMovementType.Reserved,
                                stockBefore: productWarehouse.Stock,
                                stockAfter: productWarehouse.Stock,
                                reservedBefore: reservedBefore,
                                reservedAfter: productWarehouse.ReservedStock,
                                reason: isBackordered ? "Backorder stock reservation" : "Order stock reservation",
                                referenceId: referenceLineItemId,
                                referenceType: referenceLineItemId.HasValue ? "LineItem" : null,
                                actorName: "System"));

                            await db.SaveChangesAsync(cancellationToken);

                            logger.LogInformation("Reserved {Quantity} units of product {ProductId} in warehouse {WarehouseId}. " +
                                                 "Reserved stock: {ReservedStock}, Available: {Available}, Backordered: {IsBackordered}",
                                quantity, productId, warehouseId, productWarehouse.ReservedStock, remainingAvailable, isBackordered);

                            reservedOk = true;
                            return true;
                        });

                        scope.Complete();
                    }
                    break;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    logger.LogWarning(ex, "Concurrency conflict during stock reservation for product {ProductId} in warehouse {WarehouseId}, attempt {Attempt}/{MaxAttempts}",
                        productId, warehouseId, attempt, MaxRetryAttempts);

                    if (attempt == MaxRetryAttempts)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Stock reservation failed due to concurrent updates. Please try again.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return result;
                    }

                    // Brief delay before retry to reduce collision likelihood
                    await Task.Delay(10 * attempt, cancellationToken);
                }
            }
        }
        finally
        {
            stockLock.Release();
        }

        result.ResultObject = new StockReservationResult(reservedOk, isBackordered, remainingAvailable) { IsStockShort = isStockShort };

        // Publish "After" notification outside stock lock & scope, only when tracked stock was actually mutated
        if (stockMutated && reservedOk)
        {
            await AfterCommitAsync(() => notificationPublisher.PublishAsync(
                new StockReservedNotification(productId, warehouseId, quantity, remainingAvailable),
                CancellationToken.None));
        }

        return result;
    }

    public async Task<CrudResult<bool>> ReleaseReservationAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        if (quantity <= 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Quantity must be greater than zero",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var releaseBundleComponents = await TryGetExplodedBundleComponentsAsync(productId, cancellationToken);
        if (releaseBundleComponents.Count > 0)
        {
            return (await ExecuteAtomicBundleStockOperationAsync(
                productId, releaseBundleComponents, warehouseId, quantity, BundleStockAction.Release, null, cancellationToken)).Result;
        }

        // Publish "Before" notification - handlers can cancel
        var releasingNotification = new StockReleasingNotification(productId, warehouseId, quantity);
        if (await notificationPublisher.PublishCancelableAsync(releasingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = releasingNotification.CancelReason ?? "Stock release was cancelled.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var stockMutated = false;
        var stockLock = GetStockLock(productId, warehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
            // Retry loop for concurrency conflicts (runs on a fresh EFCoreScope per attempt)
            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        stockMutated = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            var productWarehouse = await db.ProductWarehouses
                                .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

                            if (productWarehouse == null)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = $"Product {productId} not found in warehouse {warehouseId}",
                                    ResultMessageType = ResultMessageType.Error
                                });
                                return false;
                            }

                            // If stock tracking is disabled, release succeeds immediately
                            if (!productWarehouse.TrackStock)
                            {
                                logger.LogInformation("Stock reservation release skipped for product {ProductId} in warehouse {WarehouseId} (TrackStock=false)",
                                    productId, warehouseId);
                                result.ResultObject = true;
                                return false;
                            }

                            // Release the reservation
                            var reservedBefore = productWarehouse.ReservedStock;
                            productWarehouse.ReservedStock = Math.Max(0, productWarehouse.ReservedStock - quantity);

                            db.InventoryMovements.Add(_movementFactory.Create(
                                productId,
                                warehouseId,
                                InventoryMovementType.ReservationReleased,
                                stockBefore: productWarehouse.Stock,
                                stockAfter: productWarehouse.Stock,
                                reservedBefore: reservedBefore,
                                reservedAfter: productWarehouse.ReservedStock,
                                reason: "Order stock reservation released",
                                actorName: "System"));

                            await db.SaveChangesAsync(cancellationToken);

                            logger.LogInformation("Released {Quantity} units of product {ProductId} in warehouse {WarehouseId}. " +
                                                 "Reserved stock: {ReservedStock}",
                                quantity, productId, warehouseId, productWarehouse.ReservedStock);

                            result.ResultObject = true;
                            return true;
                        });

                        scope.Complete();
                    }
                    break;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    logger.LogWarning(ex, "Concurrency conflict during stock release for product {ProductId} in warehouse {WarehouseId}, attempt {Attempt}/{MaxAttempts}",
                        productId, warehouseId, attempt, MaxRetryAttempts);

                    if (attempt == MaxRetryAttempts)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Stock release failed due to concurrent updates. Please try again.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return result;
                    }

                    await Task.Delay(10 * attempt, cancellationToken);
                }
            }
        }
        finally
        {
            stockLock.Release();
        }

        // Publish "After" notification outside stock lock & scope, only when tracked stock was actually mutated
        if (stockMutated && result.ResultObject)
        {
            await AfterCommitAsync(() => notificationPublisher.PublishAsync(
                new StockReleasedNotification(productId, warehouseId, quantity),
                CancellationToken.None));
        }

        return result;
    }

    public async Task<CrudResult<bool>> AllocateStockAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        if (quantity <= 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Quantity must be greater than zero",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var allocateBundleComponents = await TryGetExplodedBundleComponentsAsync(productId, cancellationToken);
        if (allocateBundleComponents.Count > 0)
        {
            return (await ExecuteAtomicBundleStockOperationAsync(
                productId, allocateBundleComponents, warehouseId, quantity, BundleStockAction.Allocate, null, cancellationToken)).Result;
        }

        // Publish "Before" notification - handlers can cancel
        var allocatingNotification = new StockAllocatingNotification(productId, warehouseId, quantity);
        if (await notificationPublisher.PublishCancelableAsync(allocatingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = allocatingNotification.CancelReason ?? "Stock allocation was cancelled.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Variables to capture for post-allocation notifications
        int remainingStock = 0;
        int? reorderPoint = null;
        string? productName = null;
        var stockMutated = false;

        var stockLock = GetStockLock(productId, warehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
            // Retry loop for concurrency conflicts (runs on a fresh EFCoreScope per attempt)
            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        stockMutated = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            var productWarehouse = await db.ProductWarehouses
                                .Include(pw => pw.Product)
                                .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

                            if (productWarehouse == null)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = $"Product {productId} not found in warehouse {warehouseId}",
                                    ResultMessageType = ResultMessageType.Error
                                });
                                return false;
                            }

                            // If stock tracking is disabled, allocation succeeds immediately without modifying stock
                            if (!productWarehouse.TrackStock)
                            {
                                logger.LogInformation("Stock allocation skipped for product {ProductId} in warehouse {WarehouseId} (TrackStock=false)",
                                    productId, warehouseId);
                                result.ResultObject = true;
                                return false;
                            }

                            if (productWarehouse.Stock < quantity)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = $"Insufficient stock to allocate product {productId} from warehouse {warehouseId}. Stock: {productWarehouse.Stock}, Requested: {quantity}.",
                                    ResultMessageType = ResultMessageType.Error
                                });
                                return false;
                            }

                            // Deduct from both Stock and ReservedStock
                            var stockBefore = productWarehouse.Stock;
                            var reservedBefore = productWarehouse.ReservedStock;
                            productWarehouse.Stock -= quantity;
                            productWarehouse.ReservedStock = Math.Max(0, productWarehouse.ReservedStock - quantity);

                            db.InventoryMovements.Add(_movementFactory.Create(
                                productId,
                                warehouseId,
                                InventoryMovementType.Allocated,
                                stockBefore: stockBefore,
                                stockAfter: productWarehouse.Stock,
                                reservedBefore: reservedBefore,
                                reservedAfter: productWarehouse.ReservedStock,
                                reason: "Order shipment stock allocation",
                                actorName: "System"));

                            await db.SaveChangesAsync(cancellationToken);

                            // Capture values for notifications
                            remainingStock = productWarehouse.Stock;
                            reorderPoint = productWarehouse.ReorderPoint;
                            productName = productWarehouse.Product?.Name;

                            logger.LogInformation("Allocated {Quantity} units of product {ProductId} from warehouse {WarehouseId}. " +
                                                 "Remaining stock: {Stock}, Reserved: {ReservedStock}",
                                quantity, productId, warehouseId, productWarehouse.Stock, productWarehouse.ReservedStock);

                            result.ResultObject = true;
                            return true;
                        });

                        scope.Complete();
                    }
                    break;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    logger.LogWarning(ex, "Concurrency conflict during stock allocation for product {ProductId} in warehouse {WarehouseId}, attempt {Attempt}/{MaxAttempts}",
                        productId, warehouseId, attempt, MaxRetryAttempts);

                    if (attempt == MaxRetryAttempts)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Stock allocation failed due to concurrent updates. Please try again.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return result;
                    }

                    await Task.Delay(10 * attempt, cancellationToken);
                }
            }
        }
        finally
        {
            stockLock.Release();
        }

        // Publish "After" notifications and check default reassignment outside stock lock & scope
        if (stockMutated && result.ResultObject)
        {
            await AfterCommitAsync(() => FollowUpAllocationAsync(
                productId, warehouseId, quantity, remainingStock, reorderPoint, productName));
        }

        return result;
    }

    public async Task<CrudResult<bool>> AllocateStockAsync(
        AllocateStockParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (result, changes) = await new StockAllocator(efCoreScopeProvider, notificationPublisher, _movementFactory)
            .AllocateAsync(parameters, cancellationToken);
        foreach (var (stock, quantity) in changes)
        {
            await AfterCommitAsync(() => FollowUpAllocationAsync(
                stock.ProductId, stock.WarehouseId, quantity, stock.Stock, stock.ReorderPoint, stock.Product?.Name));
        }

        return result;
    }

    public async Task<int> GetAvailableStockAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default)
    {
        var bundleComponents = await TryGetExplodedBundleComponentsAsync(productId, cancellationToken);
        if (bundleComponents.Count > 0)
        {
            using var bScope = efCoreScopeProvider.CreateScope();
            var bundleAvail = await bScope.ExecuteWithContextAsync(async db =>
            {
                var compIds = bundleComponents.Select(c => c.ComponentProductId).Distinct().ToList();
                var stockRows = await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => pw.WarehouseId == warehouseId && compIds.Contains(pw.ProductId))
                    .ToDictionaryAsync(pw => pw.ProductId, cancellationToken);

                var floorMin = int.MaxValue;
                foreach (var comp in bundleComponents)
                {
                    if (!stockRows.TryGetValue(comp.ComponentProductId, out var pw)) return 0;
                    if (!pw.TrackStock) continue;
                    var compAvail = Math.Max(0, pw.Stock - pw.ReservedStock);
                    var kitsPossible = compAvail / Math.Max(1, comp.Quantity);
                    if (kitsPossible < floorMin) floorMin = kitsPossible;
                }

                return floorMin;
            });
            bScope.Complete();
            return bundleAvail;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var productWarehouse = await db.ProductWarehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

            if (productWarehouse == null)
                return 0;

            // If stock is not tracked, return unlimited availability
            if (!productWarehouse.TrackStock)
                return int.MaxValue;

            // Return available stock (current stock minus reserved stock)
            return Math.Max(0, productWarehouse.Stock - productWarehouse.ReservedStock);
        });
        scope.Complete();
        return result;
    }

    public async Task<CrudResult<bool>> ValidateStockAvailabilityAsync(
        Order order,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        if (order.LineItems == null || !order.LineItems.Any())
        {
            result.ResultObject = true;
            return result;
        }

        // Group by ProductId so duplicate line items for the same SKU are summed together
        var groupedItems = order.LineItems
            .Where(li => li.ProductId.HasValue)
            .GroupBy(li => li.ProductId!.Value)
            .Select(g => new
            {
                ProductId = g.Key,
                Name = g.First().Name,
                Quantity = g.Sum(li => li.Quantity)
            })
            .ToList();

        if (groupedItems.Count == 0)
        {
            result.ResultObject = true;
            return result;
        }

        var productIds = groupedItems.Select(i => i.ProductId).ToList();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            List<string> validationErrors = [];

            // Expand any ExplodeComponents bundle items into their leaf component demands so shared components
            // across bundles and standalone items are validated accurately in aggregate.
            var expandedDemands = new Dictionary<Guid, (string Name, int Quantity)>();
            foreach (var item in groupedItems)
            {
                var bundleComps = await ResolveExplodedBundleComponentsInDbAsync(db, item.ProductId, cancellationToken);
                if (bundleComps.Count > 0)
                {
                    foreach (var comp in bundleComps)
                    {
                        var compQty = comp.Quantity * item.Quantity;
                        if (expandedDemands.TryGetValue(comp.ComponentProductId, out var existing))
                        {
                            expandedDemands[comp.ComponentProductId] = (existing.Name, existing.Quantity + compQty);
                        }
                        else
                        {
                            expandedDemands[comp.ComponentProductId] = ($"{item.Name} (component)", compQty);
                        }
                    }
                }
                else
                {
                    if (expandedDemands.TryGetValue(item.ProductId, out var existing))
                    {
                        expandedDemands[item.ProductId] = (existing.Name, existing.Quantity + item.Quantity);
                    }
                    else
                    {
                        expandedDemands[item.ProductId] = (item.Name ?? item.ProductId.ToString(), item.Quantity);
                    }
                }
            }

            var demandProductIds = expandedDemands.Keys.ToList();
            var productWarehouses = await db.ProductWarehouses
                .AsNoTracking()
                .Where(pw => pw.WarehouseId == order.WarehouseId && demandProductIds.Contains(pw.ProductId))
                .ToDictionaryAsync(pw => pw.ProductId, cancellationToken);

            foreach (var (demandProductId, demand) in expandedDemands)
            {
                if (!productWarehouses.TryGetValue(demandProductId, out var productWarehouse))
                {
                    validationErrors.Add($"Product {demand.Name} not found in warehouse");
                    continue;
                }

                // Skip validation if stock tracking is disabled
                if (!productWarehouse.TrackStock)
                    continue;

                var reservable = GetReservableQuantity(productWarehouse);
                if (reservable < demand.Quantity)
                {
                    var availableDisplay = Math.Max(0L, reservable);
                    validationErrors.Add($"Insufficient stock for {demand.Name}. Available: {availableDisplay}, Required: {demand.Quantity}");
                }
            }

            if (validationErrors.Any())
            {
                foreach (var error in validationErrors)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = error,
                        ResultMessageType = ResultMessageType.Error
                    });
                }
                return false;
            }

            result.ResultObject = true;
            return true;
        });

        scope.Complete();
        return result;
    }

    public async Task<bool> IsStockTrackedAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var bundleComps = await ResolveExplodedBundleComponentsInDbAsync(db, productId, cancellationToken);
            if (bundleComps.Count > 0)
            {
                var compIds = bundleComps.Select(c => c.ComponentProductId).Distinct().ToList();
                return await db.ProductWarehouses
                    .AsNoTracking()
                    .AnyAsync(pw => pw.WarehouseId == warehouseId && compIds.Contains(pw.ProductId) && pw.TrackStock, cancellationToken);
            }

            var productWarehouse = await db.ProductWarehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

            return productWarehouse?.TrackStock ?? false;
        });
        scope.Complete();
        return result;
    }

    public async Task<CrudResult<bool>> ReverseAllocationAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        if (quantity <= 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Quantity must be greater than zero",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var reverseBundleComponents = await TryGetExplodedBundleComponentsAsync(productId, cancellationToken);
        if (reverseBundleComponents.Count > 0)
        {
            return (await ExecuteAtomicBundleStockOperationAsync(
                productId, reverseBundleComponents, warehouseId, quantity, BundleStockAction.Reverse, null, cancellationToken)).Result;
        }

        // Variables to capture for notification
        int previousStock = 0;
        int newStock = 0;
        var stockMutated = false;

        var stockLock = GetStockLock(productId, warehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
            // Retry loop for concurrency conflicts (runs on a fresh EFCoreScope per attempt)
            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        stockMutated = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            var productWarehouse = await db.ProductWarehouses
                                .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

                            if (productWarehouse == null)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = $"Product {productId} not found in warehouse {warehouseId}",
                                    ResultMessageType = ResultMessageType.Error
                                });
                                return false;
                            }

                            // If stock tracking is disabled, reversal succeeds immediately without modifying stock
                            if (!productWarehouse.TrackStock)
                            {
                                logger.LogInformation("Stock reversal skipped for product {ProductId} in warehouse {WarehouseId} (TrackStock=false)",
                                    productId, warehouseId);
                                result.ResultObject = true;
                                return false;
                            }

                            // Capture previous stock for notification
                            previousStock = productWarehouse.Stock;

                            // Add quantity back to stock (ReservedStock was already decremented during allocation)
                            productWarehouse.Stock += quantity;
                            newStock = productWarehouse.Stock;

                            db.InventoryMovements.Add(_movementFactory.Create(
                                productId,
                                warehouseId,
                                InventoryMovementType.AllocationReversed,
                                stockBefore: previousStock,
                                stockAfter: newStock,
                                reservedBefore: productWarehouse.ReservedStock,
                                reservedAfter: productWarehouse.ReservedStock,
                                reason: "Shipment reversal/return",
                                actorName: "System"));

                            await db.SaveChangesAsync(cancellationToken);

                            logger.LogInformation("Reversed allocation of {Quantity} units of product {ProductId} to warehouse {WarehouseId}. " +
                                                 "Previous stock: {PreviousStock}, New stock: {NewStock}",
                                quantity, productId, warehouseId, previousStock, newStock);

                            result.ResultObject = true;
                            return true;
                        });

                        scope.Complete();
                    }
                    break;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    logger.LogWarning(ex, "Concurrency conflict during stock reversal for product {ProductId} in warehouse {WarehouseId}, attempt {Attempt}/{MaxAttempts}",
                        productId, warehouseId, attempt, MaxRetryAttempts);

                    if (attempt == MaxRetryAttempts)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Stock reversal failed due to concurrent updates. Please try again.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return result;
                    }

                    await Task.Delay(10 * attempt, cancellationToken);
                }
            }
        }
        finally
        {
            stockLock.Release();
        }

        // Publish adjustment notification outside stock lock & scope, only when tracked stock was actually mutated
        if (stockMutated && result.ResultObject)
        {
            await AfterCommitAsync(() => notificationPublisher.PublishAsync(
                new StockAdjustedNotification(productId, warehouseId, previousStock, newStock, "Shipment reversal/return"),
                CancellationToken.None));
        }

        return result;
    }

    public async Task<CrudResult<bool>> RestoreAllocationToReservationAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        if (quantity <= 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Quantity must be greater than zero",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var restoreBundleComponents = await TryGetExplodedBundleComponentsAsync(productId, cancellationToken);
        if (restoreBundleComponents.Count > 0)
        {
            return (await ExecuteAtomicBundleStockOperationAsync(
                productId, restoreBundleComponents, warehouseId, quantity, BundleStockAction.RestoreToReservation, null, cancellationToken)).Result;
        }

        var previousStock = 0;
        var newStock = 0;
        var stockMutated = false;

        var stockLock = GetStockLock(productId, warehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        stockMutated = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            var productWarehouse = await db.ProductWarehouses
                                .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

                            if (productWarehouse == null)
                            {
                                result.Messages.Add(new ResultMessage
                                {
                                    Message = $"Product {productId} not found in warehouse {warehouseId}",
                                    ResultMessageType = ResultMessageType.Error
                                });
                                return false;
                            }

                            if (!productWarehouse.TrackStock)
                            {
                                logger.LogInformation(
                                    "Stock allocation-to-reservation restore skipped for product {ProductId} in warehouse {WarehouseId} (TrackStock=false)",
                                    productId, warehouseId);
                                result.ResultObject = true;
                                return false;
                            }

                            previousStock = productWarehouse.Stock;
                            var reservedBefore = productWarehouse.ReservedStock;

                            // Atomically restore both Stock and ReservedStock so the active order keeps its reservation
                            productWarehouse.Stock += quantity;
                            productWarehouse.ReservedStock += quantity;
                            newStock = productWarehouse.Stock;

                            db.InventoryMovements.Add(_movementFactory.Create(
                                productId,
                                warehouseId,
                                InventoryMovementType.AllocationRestoredToReservation,
                                stockBefore: previousStock,
                                stockAfter: newStock,
                                reservedBefore: reservedBefore,
                                reservedAfter: productWarehouse.ReservedStock,
                                reason: "Shipment cancelled/deleted - returned to reserved stock",
                                actorName: "System"));

                            await db.SaveChangesAsync(cancellationToken);

                            logger.LogInformation(
                                "Restored allocated {Quantity} units of product {ProductId} in warehouse {WarehouseId} back to reserved stock. " +
                                "Stock: {PreviousStock} -> {NewStock}, ReservedStock: {ReservedStock}",
                                quantity, productId, warehouseId, previousStock, newStock, productWarehouse.ReservedStock);

                            result.ResultObject = true;
                            return true;
                        });

                        scope.Complete();
                    }
                    break;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    logger.LogWarning(
                        ex,
                        "Concurrency conflict during stock restore-to-reservation for product {ProductId} in warehouse {WarehouseId}, attempt {Attempt}/{MaxAttempts}",
                        productId, warehouseId, attempt, MaxRetryAttempts);

                    if (attempt == MaxRetryAttempts)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "Stock restoration failed due to concurrent updates. Please try again.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return result;
                    }

                    await Task.Delay(10 * attempt, cancellationToken);
                }
            }
        }
        finally
        {
            stockLock.Release();
        }

        if (stockMutated && result.ResultObject)
        {
            await AfterCommitAsync(() => notificationPublisher.PublishAsync(
                new StockAdjustedNotification(productId, warehouseId, previousStock, newStock, "Shipment cancelled/deleted - returned to reserved stock"),
                CancellationToken.None));
        }

        return result;
    }

    public async Task<ValidateBasketStockResult> ValidateBasketStockAsync(
        IEnumerable<(Guid ProductId, Guid WarehouseId, int Quantity)> items,
        CancellationToken cancellationToken = default)
    {
        var itemList = items.ToList();
        if (itemList.Count == 0)
            return new ValidateBasketStockResult(true, []);

        // Aggregate quantities per product-warehouse combination (handles split quantities),
        // expanding ExplodeComponents bundles into their underlying component requirements (P5.2).
        var expandedItems = new List<(Guid ProductId, Guid WarehouseId, int Quantity)>();
        foreach (var item in itemList)
        {
            var comps = await TryGetExplodedBundleComponentsAsync(item.ProductId, cancellationToken);
            if (comps.Count > 0)
            {
                foreach (var comp in comps)
                {
                    expandedItems.Add((comp.ComponentProductId, item.WarehouseId, comp.Quantity * item.Quantity));
                }
            }
            else
            {
                expandedItems.Add(item);
            }
        }

        var aggregated = expandedItems
            .GroupBy(i => (i.ProductId, i.WarehouseId))
            .Select(g => (g.Key.ProductId, g.Key.WarehouseId, Quantity: g.Sum(x => x.Quantity)))
            .ToList();

        var productIds = aggregated.Select(i => i.ProductId).Distinct().ToList();
        var warehouseIds = aggregated.Select(i => i.WarehouseId).Distinct().ToList();

        using var scope = efCoreScopeProvider.CreateScope();
        var unavailable = await scope.ExecuteWithContextAsync(async db =>
        {
            var productWarehouses = new List<ProductWarehouse>();
            foreach (var productChunk in productIds.Chunk(500))
            {
                var pIds = productChunk.ToList();
                var batch = await db.ProductWarehouses
                    .AsNoTracking()
                    .Include(pw => pw.Product)
                    .Where(pw => pIds.Contains(pw.ProductId) && warehouseIds.Contains(pw.WarehouseId))
                    .ToListAsync(cancellationToken);
                productWarehouses.AddRange(batch);
            }

            var lookup = productWarehouses.ToDictionary(pw => (pw.ProductId, pw.WarehouseId));

            List<StockValidationItem> issues = [];
            foreach (var (productId, warehouseId, quantity) in aggregated)
            {
                if (!lookup.TryGetValue((productId, warehouseId), out var pw))
                {
                    issues.Add(new StockValidationItem(productId, "Unknown product", quantity, 0, warehouseId));
                    continue;
                }

                // Skip untracked items - they're always available
                if (!pw.TrackStock)
                    continue;

                var reservable = GetReservableQuantity(pw);
                if (reservable < quantity)
                {
                    issues.Add(new StockValidationItem(
                        productId,
                        pw.Product?.Name ?? "Unknown",
                        quantity,
                        (int)Math.Clamp(reservable, 0L, int.MaxValue),
                        warehouseId));
                }
            }

            return issues;
        });

        scope.Complete();
        var issues = unavailable ?? new List<StockValidationItem>();
        return new ValidateBasketStockResult(issues.Count == 0, issues);
    }

    /// <summary>
    /// Gets a product by its ID to check if it's the default variant.
    /// </summary>
    private async Task<Products.Models.Product?> GetProductByIdAsync(Guid productId, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var product = await scope.ExecuteWithContextAsync(async db =>
            await db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId, ct));
        scope.Complete();
        return product;
    }
}
