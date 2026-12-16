using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

/// <summary>
/// FIFO backorder promotion coordinator. Runs per-warehouse under a striped lock so concurrent
/// stock adjustments or reservation releases never double-promote awaiting orders.
/// </summary>
public class BackorderPromotionService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    ILogger<BackorderPromotionService> logger) : IBackorderPromotionService
{
    private static readonly SemaphoreSlim[] WarehouseLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GetWarehouseLock(Guid warehouseId) =>
        WarehouseLocks[(warehouseId.GetHashCode() & int.MaxValue) % WarehouseLocks.Length];

    public async Task<int> PromoteAwaitingStockOrdersAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default)
    {
        if (warehouseId == Guid.Empty)
        {
            return 0;
        }

        var warehouseLock = GetWarehouseLock(warehouseId);
        await warehouseLock.WaitAsync(cancellationToken);
        try
        {
            List<Guid> ordersToPromote;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                ordersToPromote = await scope.ExecuteWithContextAsync(async db =>
                {
                    // Load all active AwaitingStock orders at this warehouse in strict FIFO order
                    var awaitingOrders = await db.Orders
                        .AsNoTracking()
                        .Include(o => o.LineItems)
                        .Where(o =>
                            o.WarehouseId == warehouseId &&
                            o.Status == OrderStatus.AwaitingStock &&
                            o.Invoice != null &&
                            !o.Invoice.IsCancelled &&
                            !o.Invoice.IsDeleted)
                        .OrderBy(o => o.DateCreated)
                        .ThenBy(o => o.Id)
                        .ToListAsync(cancellationToken);

                    if (awaitingOrders.Count == 0)
                    {
                        return new List<Guid>();
                    }

                    // Expand each order's product demands (resolving exploded bundles into leaf components)
                    var bundleComponentCache = new Dictionary<Guid, List<Models.ProductBundleComponent>>();
                    var orderDemands = new List<(Guid OrderId, Dictionary<Guid, int> Demands)>(awaitingOrders.Count);
                    var allDemandProductIds = new HashSet<Guid>();

                    foreach (var order in awaitingOrders)
                    {
                        var demands = new Dictionary<Guid, int>();
                        var productLines = (order.LineItems ?? [])
                            .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue && li.Quantity > 0);

                        foreach (var li in productLines)
                        {
                            var pid = li.ProductId!.Value;
                            if (!bundleComponentCache.TryGetValue(pid, out var comps))
                            {
                                comps = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, pid, cancellationToken);
                                bundleComponentCache[pid] = comps;
                            }

                            if (comps.Count > 0)
                            {
                                foreach (var comp in comps)
                                {
                                    var qty = comp.Quantity * li.Quantity;
                                    demands[comp.ComponentProductId] = demands.GetValueOrDefault(comp.ComponentProductId) + qty;
                                    allDemandProductIds.Add(comp.ComponentProductId);
                                }
                            }
                            else
                            {
                                demands[pid] = demands.GetValueOrDefault(pid) + li.Quantity;
                                allDemandProductIds.Add(pid);
                            }
                        }

                        orderDemands.Add((order.Id, demands));
                    }

                    // Short-circuit if the replenished product isn't needed by any awaiting order at this warehouse
                    if (productId != Guid.Empty && !allDemandProductIds.Contains(productId))
                    {
                        return new List<Guid>();
                    }

                    var productIdsList = allDemandProductIds.ToList();
                    var productWarehouses = productIdsList.Count > 0
                        ? await db.ProductWarehouses
                            .AsNoTracking()
                            .Where(pw => pw.WarehouseId == warehouseId && productIdsList.Contains(pw.ProductId))
                            .ToDictionaryAsync(pw => pw.ProductId, cancellationToken)
                        : [];

                    // Total tracked demand across all awaiting-stock orders at this warehouse
                    var totalAwaitingDemand = new Dictionary<Guid, int>();
                    foreach (var (_, demands) in orderDemands)
                    {
                        foreach (var (pid, qty) in demands)
                        {
                            if (productWarehouses.TryGetValue(pid, out var pw) && pw.TrackStock)
                            {
                                totalAwaitingDemand[pid] = totalAwaitingDemand.GetValueOrDefault(pid) + qty;
                            }
                        }
                    }

                    // Stock available to satisfy awaiting orders without encroaching on non-awaiting reservations
                    // (ReadyToFulfill/Processing/OnHold orders and active DraftOrder inventory holds).
                    var remainingForAwaiting = new Dictionary<Guid, int>();
                    foreach (var (pid, awaitingQty) in totalAwaitingDemand)
                    {
                        var pw = productWarehouses[pid];
                        var nonAwaitingReserved = Math.Max(0, pw.ReservedStock - awaitingQty);
                        remainingForAwaiting[pid] = Math.Max(0, pw.Stock - nonAwaitingReserved);
                    }

                    var promotable = new List<Guid>();
                    var fifoBlockedProducts = new HashSet<Guid>();

                    foreach (var (orderId, demands) in orderDemands)
                    {
                        var canPromote = true;
                        var blockingProducts = new List<Guid>();

                        foreach (var (pid, qty) in demands)
                        {
                            if (!productWarehouses.TryGetValue(pid, out var pw) || !pw.TrackStock)
                            {
                                continue;
                            }

                            if (fifoBlockedProducts.Contains(pid) ||
                                remainingForAwaiting.GetValueOrDefault(pid, 0) < qty)
                            {
                                canPromote = false;
                                blockingProducts.Add(pid);
                            }
                        }

                        if (canPromote)
                        {
                            foreach (var (pid, qty) in demands)
                            {
                                if (remainingForAwaiting.ContainsKey(pid))
                                {
                                    remainingForAwaiting[pid] -= qty;
                                }
                            }

                            promotable.Add(orderId);
                        }
                        else
                        {
                            // Preserve strict FIFO fairness: prevent younger smaller orders from jumping
                            // ahead of an older awaiting order for any constrained product.
                            foreach (var blockedPid in blockingProducts)
                            {
                                fifoBlockedProducts.Add(blockedPid);
                            }
                        }
                    }

                    return promotable;
                });

                scope.Complete();
            }

            if (ordersToPromote.Count == 0)
            {
                return 0;
            }

            var promotedCount = 0;
            foreach (var orderId in ordersToPromote)
            {
                var updateResult = await invoiceService.UpdateOrderStatusAsync(
                    new UpdateOrderStatusParameters
                    {
                        OrderId = orderId,
                        NewStatus = OrderStatus.ReadyToFulfill,
                        Reason = "Stock replenished — promoted from backorder queue (FIFO)"
                    },
                    cancellationToken);

                if (updateResult.Success)
                {
                    promotedCount++;
                    logger.LogInformation(
                        "Promoted backordered order {OrderId} from AwaitingStock to ReadyToFulfill at warehouse {WarehouseId}.",
                        orderId,
                        warehouseId);
                }
                else
                {
                    logger.LogWarning(
                        "Failed to promote backordered order {OrderId} at warehouse {WarehouseId}: {Error}",
                        orderId,
                        warehouseId,
                        updateResult.Messages.FirstOrDefault()?.Message ?? "Unknown error");
                }
            }

            return promotedCount;
        }
        finally
        {
            warehouseLock.Release();
        }
    }
}
