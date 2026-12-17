using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

/// <summary>
/// FIFO backorder promotion coordinator. Runs per-warehouse under a striped warehouse lock and
/// serializes stock snapshot reads with <see cref="InventoryService"/> stock locks so concurrent
/// stock adjustments, reservations, or releases never over-commit physical inventory or violate FIFO order.
/// </summary>
public class BackorderPromotionService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    ILogger<BackorderPromotionService> logger,
    IPaymentService? paymentService = null) : IBackorderPromotionService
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
            // Phase 1: Discover candidate product IDs demanded by awaiting-stock orders at this warehouse
            // so we can acquire matching InventoryService stock locks in canonical sorted order.
            HashSet<Guid> candidateProductIds;
            using (var discoverScope = efCoreScopeProvider.CreateScope())
            {
                candidateProductIds = await discoverScope.ExecuteWithContextAsync(async db =>
                {
                    var lineProductIds = await db.LineItems
                        .AsNoTracking()
                        .Where(li =>
                            li.LineItemType == LineItemType.Product &&
                            li.ProductId.HasValue &&
                            li.Quantity > 0 &&
                            li.Order != null &&
                            li.Order.WarehouseId == warehouseId &&
                            li.Order.Status == OrderStatus.AwaitingStock &&
                            li.Order.Invoice != null &&
                            !li.Order.Invoice.IsCancelled &&
                            !li.Order.Invoice.IsDeleted)
                        .Select(li => li.ProductId!.Value)
                        .Distinct()
                        .ToListAsync(cancellationToken);

                    var resolved = new HashSet<Guid>();
                    foreach (var pid in lineProductIds)
                    {
                        var comps = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, pid, cancellationToken);
                        if (comps.Count > 0)
                        {
                            foreach (var comp in comps)
                            {
                                resolved.Add(comp.ComponentProductId);
                            }
                        }
                        else
                        {
                            resolved.Add(pid);
                        }
                    }

                    return resolved;
                });
                discoverScope.Complete();
            }

            if (candidateProductIds.Count == 0)
            {
                return 0;
            }

            if (productId != Guid.Empty && !candidateProductIds.Contains(productId))
            {
                return 0;
            }

            // Phase 2: Acquire InventoryService stock locks in sorted order while computing the
            // authoritative physical-stock snapshot and strict FIFO promotion list.
            // Release stock locks before calling UpdateOrderStatusAsync (which takes InvoicePaymentLocks)
            // so there is zero lock-order cycle between StockLocks and InvoicePaymentLocks.
            List<Guid> ordersToPromote;
            var stockLocks = InventoryService.GetSortedStockLocks(candidateProductIds, warehouseId);
            var acquiredStockLocks = 0;
            try
            {
                foreach (var sem in stockLocks)
                {
                    await sem.WaitAsync(cancellationToken);
                    acquiredStockLocks++;
                }

                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    ordersToPromote = await scope.ExecuteWithContextAsync(async db =>
                    {
                        // Load all active AwaitingStock orders at this warehouse in strict FIFO order
                        var awaitingOrders = await db.Orders
                            .AsNoTracking()
                            .Include(o => o.LineItems)
                            .Include(o => o.Invoice)
                                .ThenInclude(i => i!.Payments)
                            .AsSplitQuery()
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
                        var bundleComponentCache = new Dictionary<Guid, List<ProductBundleComponent>>();
                        var orderDemands = new List<(Guid OrderId, bool IsEligibleForFulfilment, Dictionary<Guid, int> Demands)>(awaitingOrders.Count);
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

                            var isEligible = IsInvoiceEligibleForPromotion(order.Invoice);
                            orderDemands.Add((order.Id, isEligible, demands));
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

                        // Total tracked demand across ALL awaiting-stock orders (paid & unpaid) at this warehouse
                        // so non-awaiting reservations (ReadyToFulfill/Processing/OnHold/Draft holds) are computed accurately.
                        var totalAwaitingDemand = new Dictionary<Guid, int>();
                        foreach (var (_, _, demands) in orderDemands)
                        {
                            foreach (var (pid, qty) in demands)
                            {
                                if (productWarehouses.TryGetValue(pid, out var pw) && pw.TrackStock)
                                {
                                    totalAwaitingDemand[pid] = totalAwaitingDemand.GetValueOrDefault(pid) + qty;
                                }
                            }
                        }

                        // Physical stock available to satisfy awaiting orders without encroaching on non-awaiting reservations
                        var remainingForAwaiting = new Dictionary<Guid, int>();
                        foreach (var (pid, awaitingQty) in totalAwaitingDemand)
                        {
                            var pw = productWarehouses[pid];
                            var nonAwaitingReserved = Math.Max(0, pw.ReservedStock - awaitingQty);
                            remainingForAwaiting[pid] = Math.Max(0, pw.Stock - nonAwaitingReserved);
                        }

                        var promotable = new List<Guid>();
                        var fifoBlockedProducts = new HashSet<Guid>();

                        foreach (var (orderId, isEligibleForFulfilment, demands) in orderDemands)
                        {
                            // Unpaid/abandoned orders must neither promote nor block paid customers behind them in FIFO order.
                            if (!isEligibleForFulfilment)
                            {
                                continue;
                            }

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
                                // Preserve strict FIFO fairness AND prevent multi-line starvation:
                                // 1) Block younger orders from jumping ahead on constrained products.
                                // 2) Reserve this older order's already-available lines from remainingForAwaiting
                                //    so younger orders cannot steal physical stock that backs this older order.
                                foreach (var blockedPid in blockingProducts)
                                {
                                    fifoBlockedProducts.Add(blockedPid);
                                }

                                foreach (var (pid, qty) in demands)
                                {
                                    if (remainingForAwaiting.TryGetValue(pid, out var avail) && avail > 0)
                                    {
                                        remainingForAwaiting[pid] = Math.Max(0, avail - qty);
                                    }
                                }
                            }
                        }

                        return promotable;
                    });

                    scope.Complete();
                }
            }
            finally
            {
                for (var i = acquiredStockLocks - 1; i >= 0; i--)
                {
                    stockLocks[i].Release();
                }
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
                        ExpectedCurrentStatus = OrderStatus.AwaitingStock,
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

    private bool IsInvoiceEligibleForPromotion(Invoice? invoice)
    {
        if (invoice == null || invoice.IsCancelled || invoice.IsDeleted)
        {
            return false;
        }

        // Approved B2B account terms invoices carry an explicit payment due date and are authorized for fulfilment.
        if (invoice.DueDate.HasValue)
        {
            return true;
        }

        if (paymentService != null)
        {
            var statusDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            });

            return statusDetails.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Authorized;
        }

        // Fallback when IPaymentService is unavailable in isolated unit tests:
        // mirror PaymentService.CalculatePaymentStatus captured/authorized checks.
        if (invoice.Total <= 0m)
        {
            return true;
        }

        var payments = invoice.Payments ?? [];
        var hasChargeback = payments.Any(p => p.PaymentSuccess && p.PaymentType == PaymentType.Chargeback);
        if (hasChargeback)
        {
            return false;
        }

        var totalPaid = payments
            .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured)
            .Sum(p => p.Amount);
        var totalRefunded = payments
            .Where(p => p.PaymentSuccess && (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
            .Sum(p => Math.Abs(p.Amount));
        var totalAuthorized = payments
            .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Authorized)
            .Sum(p => p.Amount);

        return (totalPaid - totalRefunded) >= invoice.Total || totalAuthorized > 0m;
    }
}
