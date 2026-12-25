using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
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
/// FIFO backorder promotion coordinator. Serializes stock snapshot reads with <see cref="InventoryService"/> stock locks so
/// concurrent stock adjustments, reservations, or releases never over-commit physical inventory or violate FIFO order.
/// Two promotions may run at the same time, here or on another server. Both then pick the same first order, and the status
/// change goes through once. No lock is held around that change: it needs the invoice lock, and whoever has that one may
/// be promoting orders too.
/// A backordered order already holds a reservation and waits for the items behind it. An order a late payment reopened
/// may hold none: <see cref="IInvoiceService.UpdateOrderStatusAsync"/> only lets it go on once it has reserved free stock for it.
/// </summary>
public class BackorderPromotionService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    ILogger<BackorderPromotionService> logger,
    IPaymentService? paymentService = null) : IBackorderPromotionService
{
    public async Task<int> PromoteAwaitingStockOrdersAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default)
    {
        if (warehouseId == Guid.Empty)
        {
            return 0;
        }

        var promotedCount = 0;
        var attemptedOrderIds = new HashSet<Guid>();
        var filterProductId = productId;

        while (!cancellationToken.IsCancellationRequested)
        {
            // Phase 1: Discover candidate product IDs demanded by awaiting-stock orders at this warehouse
            // so we can acquire matching InventoryService stock locks in canonical sorted order.
            var (hasWaitingOrders, candidateProductIds) = await ReadAgainAfterDeadlockAsync(
                () => DiscoverCandidateProductIdsAsync(warehouseId, cancellationToken), warehouseId, cancellationToken);
            if (!hasWaitingOrders)
            {
                break;
            }

            if (filterProductId != Guid.Empty && !candidateProductIds.Contains(filterProductId))
            {
                break;
            }

            // Phase 2: Acquire InventoryService stock locks in sorted order and re-verify live physical stock
            // and strict FIFO eligibility immediately before EACH single order promotion.
            // Releasing stock locks before calling UpdateOrderStatusAsync (which takes InvoicePaymentLocks)
            // preserves global lock hierarchy (zero StockLocks <-> InvoicePaymentLocks cycle), while re-verifying
            // per order eliminates multi-order TOCTOU drift if concurrent stock adjustments occur mid-batch.
            Guid? nextOrderId = null;
            for (var lockAttempt = 0; lockAttempt < 3; lockAttempt++)
            {
                var stockLocks = InventoryService.GetSortedStockLocks(candidateProductIds, warehouseId);
                var acquiredStockLocks = 0;
                HashSet<Guid>? missingProductIds = null;
                try
                {
                    foreach (var sem in stockLocks)
                    {
                        await sem.WaitAsync(cancellationToken);
                        acquiredStockLocks++;
                    }

                    var eval = await ReadAgainAfterDeadlockAsync(
                        () => EvaluateNextPromotableOrderLockedAsync(
                            warehouseId,
                            filterProductId,
                            candidateProductIds,
                            attemptedOrderIds,
                            cancellationToken),
                        warehouseId,
                        cancellationToken);

                    if (eval.MissingProductIds is { Count: > 0 })
                    {
                        missingProductIds = eval.MissingProductIds;
                    }
                    else
                    {
                        nextOrderId = eval.NextOrderId;
                        break;
                    }
                }
                finally
                {
                    for (var i = acquiredStockLocks - 1; i >= 0; i--)
                    {
                        stockLocks[i].Release();
                    }
                }

                if (missingProductIds != null)
                {
                    candidateProductIds.UnionWith(missingProductIds);
                }
            }

            if (!nextOrderId.HasValue)
            {
                break;
            }

            // Once we have verified the replenished product is demanded and started promoting,
            // subsequent loop iterations evaluate all awaiting orders at this warehouse.
            filterProductId = Guid.Empty;
            attemptedOrderIds.Add(nextOrderId.Value);

            var updateResult = await invoiceService.UpdateOrderStatusAsync(
                new UpdateOrderStatusParameters
                {
                    OrderId = nextOrderId.Value,
                    NewStatus = OrderStatus.ReadyToFulfill,
                    ExpectedCurrentStatus = OrderStatus.AwaitingStock,
                    InternalReason = "Stock replenished — promoted from backorder queue (FIFO)"
                },
                cancellationToken);

            if (updateResult.ResultObject)
            {
                promotedCount++;
                logger.LogInformation(
                    "Promoted backordered order {OrderId} from AwaitingStock to ReadyToFulfill at warehouse {WarehouseId}.",
                    nextOrderId.Value,
                    warehouseId);
            }
            else
            {
                logger.LogWarning(
                    "Failed to promote backordered order {OrderId} at warehouse {WarehouseId}: {Error}",
                    nextOrderId.Value,
                    warehouseId,
                    updateResult.Messages.FirstOrDefault()?.Message ?? "Unknown error");
            }
        }

        return promotedCount;
    }

    /// <summary>
    /// On SQL Server these queries can lose a deadlock against somebody who changes the orders. Without another try, an order
    /// that is in stock would keep waiting.
    /// </summary>
    private async Task<T> ReadAgainAfterDeadlockAsync<T>(Func<Task<T>> read, Guid warehouseId, CancellationToken cancellationToken)
    {
        T result = default!;
        await TransientDatabaseRetry.ExecuteAsync(
            async () => result = await read(),
            logger,
            $"Reading the orders that wait for stock at warehouse {warehouseId}",
            cancellationToken,
            retriesSqliteLocks: false);
        return result;
    }

    /// <summary>
    /// The invoices that are not cancelled or deleted. Always a query of its own: one that joins them to the orders holds an
    /// order while it waits for its invoice, and that deadlocks on SQL Server with a cancellation.
    /// </summary>
    private static async Task<List<T>> ReadOpenInvoicesAsync<T>(
        MerchelloDbContext db,
        IEnumerable<Guid> invoiceIds,
        Func<IQueryable<Invoice>, IQueryable<T>> shape,
        CancellationToken cancellationToken)
    {
        const int maxParameters = 500;
        List<T> open = [];
        foreach (var ids in invoiceIds.Distinct().Chunk(maxParameters))
        {
            open.AddRange(await shape(db.Invoices.AsNoTracking().Where(i => ids.Contains(i.Id) && !i.IsCancelled && !i.IsDeleted))
                .ToListAsync(cancellationToken));
        }

        return open;
    }

    /// <summary>
    /// The products that waiting orders need. An order can wait without needing any, after staff replaced its product.
    /// </summary>
    private async Task<(bool HasWaitingOrders, HashSet<Guid> ProductIds)> DiscoverCandidateProductIdsAsync(
        Guid warehouseId,
        CancellationToken cancellationToken)
    {
        using var discoverScope = efCoreScopeProvider.CreateScope();
        var candidates = await discoverScope.ExecuteWithContextAsync(async db =>
        {
            var lineProductIds = await db.LineItems
                .AsNoTracking()
                .Where(li =>
                    li.LineItemType == LineItemType.Product &&
                    li.ProductId.HasValue &&
                    li.Quantity > 0 &&
                    li.Order != null &&
                    li.Order.WarehouseId == warehouseId &&
                    li.Order.Status == OrderStatus.AwaitingStock)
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

            // Without a look at the invoice: a join of orders and invoices can deadlock with a cancellation
            var hasWaitingOrders = resolved.Count > 0 || await db.Orders.AnyAsync(
                o => o.WarehouseId == warehouseId && o.Status == OrderStatus.AwaitingStock, cancellationToken);
            return (hasWaitingOrders, resolved);
        });
        discoverScope.Complete();
        return candidates;
    }

    private async Task<(Guid? NextOrderId, HashSet<Guid>? MissingProductIds)> EvaluateNextPromotableOrderLockedAsync(
        Guid warehouseId,
        Guid filterProductId,
        HashSet<Guid> lockedProductIds,
        HashSet<Guid> attemptedOrderIds,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var evaluation = await scope.ExecuteWithContextAsync(async db =>
        {
            // Load all active AwaitingStock orders at this warehouse in strict FIFO order
            var awaitingOrders = await db.Orders
                .AsNoTracking()
                .Include(o => o.LineItems)
                .Include(o => o.Shipments)
                .AsSplitQuery()
                .Where(o => o.WarehouseId == warehouseId && o.Status == OrderStatus.AwaitingStock)
                .OrderBy(o => o.DateCreated)
                .ThenBy(o => o.Id)
                .ToListAsync(cancellationToken);
            var openInvoices = (await ReadOpenInvoicesAsync(
                    db, awaitingOrders.Select(o => o.InvoiceId), invoices => invoices.Include(i => i.Payments).AsSplitQuery(), cancellationToken))
                .ToDictionary(i => i.Id);
            foreach (var order in awaitingOrders)
            {
                order.Invoice = openInvoices.GetValueOrDefault(order.InvoiceId);
            }

            awaitingOrders.RemoveAll(o => o.Invoice == null);

            if (awaitingOrders.Count == 0)
            {
                return (NextOrderId: (Guid?)null, MissingProductIds: (HashSet<Guid>?)null);
            }

            // Expand each order's product demands (resolving exploded bundles into leaf components)
            var bundleComponentCache = new Dictionary<Guid, List<ProductBundleComponent>>();
            var orderDemands = new List<(Guid OrderId, bool IsEligibleForFulfilment, Dictionary<Guid, int> Demands, Dictionary<Guid, int> Unreserved)>(awaitingOrders.Count);
            var allDemandProductIds = new HashSet<Guid>();

            foreach (var order in awaitingOrders)
            {
                var demands = new Dictionary<Guid, int>();
                var unreservedUnits = UnreservedStock.Get(order);
                var unreserved = unreservedUnits.Count > 0
                    ? (await OrderStock.GetNeedsAsync(db, order, cancellationToken)).Unreserved
                    : [];
                allDemandProductIds.UnionWith(unreserved.Keys);

                var productLines = (order.LineItems ?? [])
                    .Where(li => li.LineItemType == LineItemType.Product && li.ProductId.HasValue && li.Quantity > 0);

                foreach (var li in productLines)
                {
                    var reservedQuantity = li.Quantity - unreservedUnits.GetValueOrDefault(li.Id);
                    if (reservedQuantity <= 0)
                    {
                        continue;
                    }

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
                            var qty = comp.Quantity * reservedQuantity;
                            demands[comp.ComponentProductId] = demands.GetValueOrDefault(comp.ComponentProductId) + qty;
                            allDemandProductIds.Add(comp.ComponentProductId);
                        }
                    }
                    else
                    {
                        demands[pid] = demands.GetValueOrDefault(pid) + reservedQuantity;
                        allDemandProductIds.Add(pid);
                    }
                }

                var isEligible = IsInvoiceEligibleForPromotion(order);
                orderDemands.Add((order.Id, isEligible, demands, unreserved));
            }

            // Ensure every demanded product had its InventoryService stock lock acquired before making a decision
            var missingLocks = allDemandProductIds
                .Where(pid => !lockedProductIds.Contains(pid))
                .ToHashSet();
            if (missingLocks.Count > 0)
            {
                return (NextOrderId: (Guid?)null, MissingProductIds: missingLocks);
            }

            // Short-circuit if the replenished product isn't needed by any awaiting order at this warehouse
            if (filterProductId != Guid.Empty && !allDemandProductIds.Contains(filterProductId))
            {
                return (NextOrderId: (Guid?)null, MissingProductIds: (HashSet<Guid>?)null);
            }

            var productIdsList = allDemandProductIds.ToList();
            var productWarehouses = productIdsList.Count > 0
                ? await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => pw.WarehouseId == warehouseId && productIdsList.Contains(pw.ProductId))
                    .ToDictionaryAsync(pw => pw.ProductId, cancellationToken)
                : [];

            // Total tracked demand, as far as it is reserved, across ALL awaiting-stock orders (paid & unpaid) at this warehouse
            // so non-awaiting reservations (ReadyToFulfill/Processing/OnHold/Draft holds) are computed accurately.
            var totalAwaitingDemand = new Dictionary<Guid, int>();
            foreach (var (_, _, demands, _) in orderDemands)
            {
                foreach (var (pid, qty) in demands)
                {
                    if (productWarehouses.TryGetValue(pid, out var pw) && pw.TrackStock)
                    {
                        totalAwaitingDemand[pid] = totalAwaitingDemand.GetValueOrDefault(pid) + qty;
                    }
                }
            }

            // Load active non-awaiting order demand at this warehouse for demanded products so we ALWAYS
            // protect physical stock already committed to ReadyToFulfill/Processing orders (even across
            // multi-pass promotions when ReservedStock has drifted below total demand) and guard Pending/
            // OnHold/FulfilmentFailed holds when ReservedStock drifted below totalAwaitingDemand.
            var committedNonAwaitingDemand = new Dictionary<Guid, int>();
            var pendingHoldNonAwaitingDemand = new Dictionary<Guid, int>();
            if (totalAwaitingDemand.Count > 0)
            {
                var nonAwaitingLines = await db.LineItems
                    .AsNoTracking()
                    .Where(li =>
                        li.LineItemType == LineItemType.Product &&
                        li.ProductId.HasValue &&
                        li.Quantity > 0 &&
                        li.Order != null &&
                        li.Order.WarehouseId == warehouseId &&
                        (li.Order.Status == OrderStatus.Pending ||
                         li.Order.Status == OrderStatus.ReadyToFulfill ||
                         li.Order.Status == OrderStatus.Processing ||
                         li.Order.Status == OrderStatus.OnHold ||
                         li.Order.Status == OrderStatus.FulfilmentFailed))
                    .Select(li => new { li.Id, ProductId = li.ProductId!.Value, li.Quantity, li.Order!.Status, li.Order.ExtendedData, li.Order.InvoiceId })
                    .ToListAsync(cancellationToken);
                var openInvoiceIds = (await ReadOpenInvoicesAsync(
                    db, nonAwaitingLines.Select(l => l.InvoiceId), invoices => invoices.Select(i => i.Id), cancellationToken)).ToHashSet();

                foreach (var line in nonAwaitingLines.Where(l => openInvoiceIds.Contains(l.InvoiceId)))
                {
                    if (!bundleComponentCache.TryGetValue(line.ProductId, out var comps))
                    {
                        comps = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, line.ProductId, cancellationToken);
                        bundleComponentCache[line.ProductId] = comps;
                    }

                    var targetMap = line.Status is OrderStatus.ReadyToFulfill or OrderStatus.Processing
                        ? committedNonAwaitingDemand
                        : pendingHoldNonAwaitingDemand;

                    var reservedQuantity = line.Quantity - UnreservedStock.Get(line.ExtendedData).GetValueOrDefault(line.Id);
                    if (comps.Count > 0)
                    {
                        foreach (var comp in comps)
                        {
                            if (totalAwaitingDemand.ContainsKey(comp.ComponentProductId))
                            {
                                targetMap[comp.ComponentProductId] =
                                    targetMap.GetValueOrDefault(comp.ComponentProductId) + (comp.Quantity * reservedQuantity);
                            }
                        }
                    }
                    else if (totalAwaitingDemand.ContainsKey(line.ProductId))
                    {
                        targetMap[line.ProductId] =
                            targetMap.GetValueOrDefault(line.ProductId) + reservedQuantity;
                    }
                }
            }

            // Physical stock available to satisfy awaiting orders without encroaching on non-awaiting reservations
            var remainingForAwaiting = new Dictionary<Guid, int>();
            foreach (var (pid, awaitingQty) in totalAwaitingDemand)
            {
                var pw = productWarehouses[pid];
                var effectiveStock = Math.Max(0, pw.Stock);
                var effectiveReserved = Math.Max(0, pw.ReservedStock);
                var derivedNonAwaitingReserved = Math.Max(0, effectiveReserved - awaitingQty);
                var committedDemand = committedNonAwaitingDemand.GetValueOrDefault(pid, 0);
                var guardedNonAwaitingReserved = Math.Max(derivedNonAwaitingReserved, committedDemand);

                if (effectiveReserved < awaitingQty)
                {
                    var observedWithHolds = Math.Min(
                        effectiveReserved,
                        committedDemand + pendingHoldNonAwaitingDemand.GetValueOrDefault(pid, 0));
                    guardedNonAwaitingReserved = Math.Max(guardedNonAwaitingReserved, observedWithHolds);
                }

                if (effectiveReserved < awaitingQty + committedDemand)
                {
                    logger.LogWarning(
                        "Product {ProductId} at warehouse {WarehouseId} has ReservedStock ({ReservedStock}) lower than awaiting ({AwaitingDemand}) + committed non-awaiting ({CommittedDemand}) demand; guarding non-awaiting baseline at {NonAwaitingReserved}.",
                        pid,
                        warehouseId,
                        pw.ReservedStock,
                        awaitingQty,
                        committedDemand,
                        guardedNonAwaitingReserved);
                }

                remainingForAwaiting[pid] = Math.Max(0, effectiveStock - guardedNonAwaitingReserved);
            }

            var fifoBlockedProducts = new HashSet<Guid>();

            // Orders without a reservation share what nobody has reserved, the oldest first. They neither use nor block
            // what the orders with a reservation wait for.
            var freeStock = productWarehouses
                .Where(item => item.Value.TrackStock)
                .ToDictionary(item => item.Key, item => OrderStock.GetFree(item.Value));
            void TakeFreeStock(Dictionary<Guid, int> units)
            {
                foreach (var (pid, qty) in units)
                {
                    if (freeStock.TryGetValue(pid, out var available))
                    {
                        freeStock[pid] = Math.Max(0, available - qty);
                    }
                }
            }

            foreach (var (orderId, isEligibleForFulfilment, demands, unreserved) in orderDemands)
            {
                // Unpaid/abandoned orders must neither promote nor block paid customers behind them in FIFO order.
                if (!isEligibleForFulfilment)
                {
                    continue;
                }

                // If an eligible order already failed to transition in this pass, treat it as still blocking FIFO
                // without retrying it in an infinite loop.
                if (attemptedOrderIds.Contains(orderId))
                {
                    TakeFreeStock(unreserved);
                    foreach (var (pid, qty) in demands)
                    {
                        if (productWarehouses.TryGetValue(pid, out var pw) && pw.TrackStock)
                        {
                            fifoBlockedProducts.Add(pid);
                            if (remainingForAwaiting.TryGetValue(pid, out var avail) && avail > 0)
                            {
                                remainingForAwaiting[pid] = Math.Max(0, avail - qty);
                            }
                        }
                    }

                    continue;
                }

                var canPromote = unreserved.All(item => !freeStock.TryGetValue(item.Key, out var free) || free >= item.Value);
                TakeFreeStock(unreserved);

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
                    return (NextOrderId: (Guid?)orderId, MissingProductIds: (HashSet<Guid>?)null);
                }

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

            return (NextOrderId: (Guid?)null, MissingProductIds: (HashSet<Guid>?)null);
        });

        scope.Complete();
        return evaluation;
    }

    private bool IsInvoiceEligibleForPromotion(Order order)
    {
        var invoice = order.Invoice;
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

            if (statusDetails.Status != InvoicePaymentStatus.PartiallyRefunded)
            {
                return statusDetails.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Authorized;
            }

            // Money that staff pay back from a paid order does not stop its delivery, also when it waits for stock. After a
            // late payment staff often pay back a missing item, so that order must be settled without it first.
            return LatePaymentHandler.WasHeldForLatePayment(order)
                ? statusDetails.NetPayment >= invoice.Total
                : statusDetails.BalanceDue <= 0m;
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

        return (totalPaid >= invoice.Total && totalRefunded < totalPaid) || totalAuthorized > 0m;
    }
}
