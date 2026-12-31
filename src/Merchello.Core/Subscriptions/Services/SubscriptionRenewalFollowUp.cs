using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

/// <summary>
/// What follows a renewal that is paid and saved: reserve the stock, send the order to its supplier, make the downloads and
/// tell everyone. The gateway does not report the payment again, so the invoice has an <see cref="UnfinishedWork"/> mark
/// until all of it is done, and <see cref="UnfinishedOrderJob"/> repeats what the site did not get to.
/// </summary>
internal sealed class SubscriptionRenewalFollowUp(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger logger,
    IInventoryService? inventoryService = null,
    IDigitalProductService? digitalProductService = null,
    IFulfilmentSubmissionService? fulfilmentSubmissionService = null)
{
    private const string NotDoneNote =
        "The site stopped just after this subscription renewal was paid, and Merchello could not finish the work.";

    private readonly SubscriptionNotifier _notifier = new(efCoreScopeProvider, notificationPublisher, logger);

    /// <summary>
    /// Marks a new renewal invoice. Call it before the invoice is saved. Until its stock is reserved the order says that it
    /// has none, so a cancellation in between returns nothing.
    /// </summary>
    public void Start(Invoice invoice, DateTime nowUtc)
    {
        UnfinishedWork.Start(nowUtc).Set(invoice.ExtendedData, UnfinishedWork.RenewalKey);
        foreach (var order in (invoice.Orders ?? []).Where(o => inventoryService != null && o.Status == OrderStatus.ReadyToFulfill))
        {
            SetUnreserved(order);
        }
    }

    /// <summary>Does the work for a renewal that was just saved.</summary>
    /// <param name="subscription">The renewed subscription.</param>
    /// <param name="invoice">The new invoice with its order and line items.</param>
    /// <param name="hasDownloads">Whether the product is digital or a bundle.</param>
    public async Task RunAsync(Subscription subscription, Invoice invoice, bool hasDownloads)
    {
        var isPrepared = true;
        foreach (var order in (invoice.Orders ?? []).Where(o => o.Status == OrderStatus.ReadyToFulfill))
        {
            isPrepared &= await PrepareOrderAsync(order, subscription.Id, isRepeat: false);
        }

        if (!isPrepared)
        {
            // The job repeats it, and tells everyone then
            return;
        }

        // After the stock check: an order that it put on hold gets its downloads when the hold ends
        if (hasDownloads)
        {
            await DeliverDownloadsAsync(invoice, subscription.Id, isRepeat: false);
        }

        await AnnounceAsync(subscription, invoice);
        await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoice.Id, UnfinishedWork.RenewalKey, logger);
    }

    /// <summary>
    /// Does what is missing for a renewal whose work was interrupted. Every step first looks at what the first time saved.
    /// </summary>
    public async Task RepeatAsync(Guid invoiceId, UnfinishedWork seen, CancellationToken ct)
    {
        if (await UnfinishedWorkStore.TryTakeOverAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.RenewalKey, seen, ct) is not { } mine)
        {
            return;
        }

        // From here on a request to stop is no reason to leave it half done again
        var (invoice, subscription, isLeftAlone) = await LoadAsync(invoiceId, mine.StartedAtUtc);
        var orders = invoice?.Orders?.ToList() ?? [];
        foreach (var order in orders)
        {
            await RecordEarlierReservationAsync(order);
        }

        if (invoice == null || subscription == null || isLeftAlone || orders.Any(IsHandledByStaff))
        {
            await StopAsync(
                $"{NotDoneNote} The order was cancelled, refunded or changed after that, so it was left alone. If it is still wanted, check its stock, whether it was sent and whether the customer was told.");
            return;
        }

        if (seen.IsGivenUp)
        {
            await StopAsync(
                $"{NotDoneNote} It tried several times. Check the stock of this order, whether it was sent and whether the customer was told.");
            return;
        }

        var isPrepared = true;
        foreach (var order in orders.Where(o => o.Status == OrderStatus.ReadyToFulfill))
        {
            isPrepared &= await PrepareOrderAsync(order, subscription.Id, isRepeat: true);
        }

        if (!isPrepared)
        {
            return;
        }

        var stored = await RepeatedNotifications.LoadAsync(efCoreScopeProvider, invoiceId, mine.StartedAtUtc, subscription.Id);
        using (stored.Begin())
        {
            await DeliverDownloadsAsync(invoice, subscription.Id, isRepeat: true);
            await AnnounceAsync(subscription, invoice);
        }

        await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.RenewalKey, logger);
        logger.LogWarning(
            "The site stopped after renewal invoice {InvoiceId} of subscription {SubscriptionId} was paid. The rest of the work is done now.",
            invoiceId,
            subscription.Id);

        async Task StopAsync(string note)
        {
            if (await UnfinishedWorkStore.StopAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.RenewalKey, mine, note, CancellationToken.None))
            {
                logger.LogWarning("The interrupted work after the payment of renewal invoice {InvoiceId} was not finished: {Reason}", invoiceId, note);
            }
        }
    }

    /// <summary>
    /// Holds a paid renewal order that has no stock. The record of what is not reserved keeps a later cancellation from
    /// returning stock that was never taken, and lets a release reserve it.
    /// </summary>
    public static void HoldUnreserved(Order order, string reason)
    {
        OrderHoldState.SetStatus(order, OrderStatus.OnHold, OrderHoldOwner.Staff, new OrderHoldDetails(reason, StaffName: null));
        SetUnreserved(order);
    }

    private static void SetUnreserved(Order order) =>
        UnreservedStock.Set(order, GetProductLines(order).Select(li => KeyValuePair.Create(li.Id, li.Quantity)));

    private static IEnumerable<LineItem> GetProductLines(Order order) =>
        (order.LineItems ?? []).Where(li => li.LineItemType == LineItemType.Product);

    /// <summary>
    /// The states that this work itself leaves an order in are fine. Any other status, or a shipment, comes from staff.
    /// </summary>
    private static bool IsHandledByStaff(Order order) =>
        order.FulfilmentProviderConfigurationId == null &&
        (order.Status is not (OrderStatus.ReadyToFulfill or OrderStatus.AwaitingStock or OrderStatus.OnHold or OrderStatus.Completed) ||
         order.Shipments is { Count: > 0 });

    private async Task<(Invoice? Invoice, Subscription? Subscription, bool IsLeftAlone)> LoadAsync(Guid invoiceId, DateTime startedAtUtc)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var loaded = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .AsNoTracking()
                .Include(i => i.Orders!)
                .ThenInclude(o => o.LineItems)
                .Include(i => i.Orders!)
                .ThenInclude(o => o.Shipments)
                .Include(i => i.Payments)
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == invoiceId);
            var subscription = await db.Subscriptions
                .AsNoTracking()
                .Include(s => s.Customer)
                .Include(s => s.Product)
                .FirstOrDefaultAsync(s => db.SubscriptionInvoices.Any(si => si.InvoiceId == invoiceId && si.SubscriptionId == s.Id));
            var isLeftAlone = invoice == null ||
                await UnfinishedWorkStore.IsLeftAloneAsync(db, invoice, startedAtUtc, CancellationToken.None);
            return (invoice, subscription, isLeftAlone);
        });
        scope.Complete();
        return loaded;
    }

    /// <summary>Reserves the stock and submits the order.</summary>
    /// <returns>False when it has to be tried again.</returns>
    private async Task<bool> PrepareOrderAsync(Order order, Guid subscriptionId, bool isRepeat)
    {
        if (inventoryService != null)
        {
            foreach (var line in GetProductLines(order).Where(li => li.ProductId.HasValue))
            {
                // A repeat does not reserve again: the reservation of the first time is on the order by now
                if (isRepeat && UnreservedStock.Get(order).GetValueOrDefault(line.Id) == 0)
                {
                    continue;
                }

                switch (await ReserveAsync(order, line, subscriptionId))
                {
                    case ReservationOutcome.Failed:
                        return false;
                    case ReservationOutcome.Waits:
                        return true;
                }
            }
        }

        if (fulfilmentSubmissionService != null)
        {
            try
            {
                // It never submits an order twice
                await fulfilmentSubmissionService.SubmitOrderAsync(
                    new SubmitFulfilmentOrderParameters
                    {
                        OrderId = order.Id,
                        Source = FulfilmentSubmissionSource.PaymentCreated,
                        RequirePaidInvoice = false
                    },
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to submit renewal order {OrderId} for subscription {SubscriptionId} to fulfilment.",
                    order.Id,
                    subscriptionId);
            }
        }

        return true;
    }

    private async Task<ReservationOutcome> ReserveAsync(Order order, LineItem line, Guid subscriptionId)
    {
        string? holdReason;
        var isBackordered = false;
        try
        {
            var reservation = await inventoryService!.ReserveStockDetailedAsync(
                line.ProductId!.Value,
                order.WarehouseId,
                Math.Max(1, line.Quantity),
                line.Id,
                CancellationToken.None);
            isBackordered = reservation.ResultObject?.IsBackordered == true;

            // Unreserved renewal (AllowBackorder == false & insufficient stock): place OnHold
            // rather than AwaitingStock so it never corrupts BackorderPromotionService's FIFO
            // backorder pool, steals reserved stock from ReadyToFulfill orders, or fires Waitlist emails.
            holdReason = reservation.Success && reservation.ResultObject?.Reserved == true
                ? null
                : "Not enough stock for this subscription renewal. Nothing is reserved for it.";
            if (holdReason != null)
            {
                logger.LogWarning(
                    "Insufficient stock reserving renewal order {OrderId} for subscription {SubscriptionId} (product {ProductId}, warehouse {WarehouseId}, qty {Qty}). Marking order OnHold.",
                    order.Id,
                    subscriptionId,
                    line.ProductId,
                    order.WarehouseId,
                    line.Quantity);
            }
        }
        catch (Exception ex)
        {
            holdReason = "The stock for this subscription renewal could not be checked. Nothing is reserved for it.";
            logger.LogError(
                ex,
                "Error reserving inventory for renewal order {OrderId} of subscription {SubscriptionId}. Marking order OnHold.",
                order.Id,
                subscriptionId);
        }

        try
        {
            if (holdReason != null)
            {
                await UpdateOrderAsync(order.Id, saved =>
                {
                    if (saved.Status == OrderStatus.ReadyToFulfill)
                    {
                        HoldUnreserved(saved, holdReason);
                    }
                });
                return ReservationOutcome.Waits;
            }

            var status = await RecordReservationAsync(order.Id, order.WarehouseId, line, isBackordered);
            return status == OrderStatus.ReadyToFulfill ? ReservationOutcome.Reserved : ReservationOutcome.Waits;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not save the result of the stock check on renewal order {OrderId}. It is looked at again later.", order.Id);
            return ReservationOutcome.Failed;
        }
    }

    /// <summary>
    /// The site can have stopped after the stock was reserved and before the order said so.
    /// </summary>
    private async Task RecordEarlierReservationAsync(Order order)
    {
        foreach (var line in GetProductLines(order).Where(li => UnreservedStock.Get(order).ContainsKey(li.Id)).ToList())
        {
            if (await FindEarlierReservationAsync(line.Id) is not { } isBackordered)
            {
                continue;
            }

            order.Status = await RecordReservationAsync(order.Id, order.WarehouseId, line, isBackordered);
            UnreservedStock.Take(order, line.Id, line.Quantity);
        }
    }

    /// <returns>Whether it was a backorder, or null when nothing was reserved.</returns>
    private async Task<bool?> FindEarlierReservationAsync(Guid lineItemId)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var movements = await scope.ExecuteWithContextAsync(db => db.InventoryMovements
            .AsNoTracking()
            .Where(m => m.ReferenceId == lineItemId && m.MovementType == InventoryMovementType.Reserved)
            .Select(m => new { m.ReservedAfter, m.StockAfter })
            .ToListAsync());
        scope.Complete();
        return movements.Count == 0 ? null : movements.Any(m => m.ReservedAfter > m.StockAfter);
    }

    /// <summary>
    /// Saves on the order that its stock is reserved. When it was cancelled in the meantime the stock goes back, because the
    /// cancellation saw an order without stock.
    /// </summary>
    /// <returns>The status of the order now.</returns>
    private async Task<OrderStatus> RecordReservationAsync(Guid orderId, Guid warehouseId, LineItem line, bool isBackordered)
    {
        var isNotNeeded = false;
        var status = await UpdateOrderAsync(orderId, order =>
        {
            var wasUnreserved = UnreservedStock.Get(order).ContainsKey(line.Id);
            UnreservedStock.Take(order, line.Id, line.Quantity);
            isNotNeeded = wasUnreserved && order.Status == OrderStatus.Cancelled;
            if (isBackordered && order.Status == OrderStatus.ReadyToFulfill)
            {
                order.Status = OrderStatus.AwaitingStock;
                foreach (var item in GetProductLines(order))
                {
                    item.ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
                }
            }
        });

        if (isNotNeeded)
        {
            await inventoryService!.ReleaseReservationAsync(line.ProductId!.Value, warehouseId, line.Quantity, CancellationToken.None);
        }

        return status;
    }

    private Task<OrderStatus> UpdateOrderAsync(Guid orderId, Action<Order> update) =>
        TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var status = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);
                    var order = await db.Orders.Include(o => o.LineItems).FirstOrDefaultAsync(o => o.Id == orderId);
                    if (order == null)
                    {
                        return OrderStatus.Cancelled;
                    }

                    update(order);
                    order.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync();
                    return order.Status;
                });
                scope.Complete();
                return status;
            },
            logger,
            $"Saving the stock check of renewal order {orderId}",
            CancellationToken.None);

    private async Task DeliverDownloadsAsync(Invoice invoice, Guid subscriptionId, bool isRepeat)
    {
        if (digitalProductService == null)
        {
            return;
        }

        try
        {
            var linksResult = await digitalProductService.CreateDownloadLinksWithStatusAsync(
                new CreateDownloadLinksParameters { InvoiceId = invoice.Id },
                CancellationToken.None);
            // The first time can have made the links without telling the customer
            if (linksResult is { Success: true, ResultObject: { Links.Count: > 0 } links } && (links.CreatedNewLinks || isRepeat))
            {
                await _notifier.PublishAsync(
                    new DigitalProductDeliveredNotification(invoice, links.Links),
                    nameof(DigitalProductDeliveredNotification));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to generate digital download links for renewal invoice {InvoiceId} of subscription {SubscriptionId}.",
                invoice.Id,
                subscriptionId);
        }
    }

    private Task AnnounceAsync(Subscription subscription, Invoice invoice) =>
        _notifier.PublishAsync(subscription, s => new SubscriptionRenewedNotification(s, invoice));

    private enum ReservationOutcome
    {
        Reserved,
        Waits,
        Failed
    }
}
