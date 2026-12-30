using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The rules for money that arrives for a cancelled invoice, or for a basket that was already paid. The payment is
/// always kept and always noted for staff, and nothing ships until they decide.
/// See "Late payments" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal static class LatePaymentHandler
{
    internal const string SupersededReason = "Superseded by newer checkout invoice";

    internal const string CheckoutDetailsChangedReason =
        "Checkout address jurisdiction, pickup location, or billing email changed before payment.";

    private const string ExpiredReason = "Expired unpaid checkout invoice";

    /// <summary>
    /// Gateways confirm most payments within minutes. After this the shopper may choose to pay again. The invoice itself
    /// stays protected for much longer, because a bank debit can take up to two weeks to settle. Staff wait as long before
    /// "nothing was captured" ends a capture that got no answer.
    /// </summary>
    internal static readonly TimeSpan PayAnotherWayDelay = TimeSpan.FromMinutes(15);

    internal const string PaymentInFlightMessage =
        "Your earlier payment is still being processed, so please don't pay again. We'll email you as soon as it's confirmed. If that takes longer than 15 minutes, you can come back here and pay another way.";

    private const string PaymentUnconfirmedMessage =
        "Your earlier payment is still being processed and hasn't been confirmed yet. We'll email you as soon as it is. If you're sure it didn't go through, you can pay another way.";

    private const string PaymentNeedsCheckMessage =
        "We can't tell whether your earlier payment went through, so please don't pay again. Contact us and we'll check it for you.";

    private const string PaymentHeldMessage =
        "We've already received a payment for this order, so please don't pay again. Contact us and we'll sort it out for you.";

    /// <summary>
    /// On an order this class put on hold. It stays after the hold ends, so the release can start what waited for it.
    /// </summary>
    private const string LatePaymentHoldKey = "LatePaymentHold";

    private const string StockNotReservedNote = "Stock is not reserved for the reopened order:";

    /// <summary>
    /// Whether checkout itself cancelled the invoice because it looked abandoned, rather than a person deciding to.
    /// </summary>
    internal static bool WasCancelledByCheckout(Invoice invoice)
    {
        if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.CancelledByExpirationJob, out var marker) &&
            bool.TryParse(marker.UnwrapJsonElement()?.ToString(), out var isExpired) &&
            isExpired)
        {
            return true;
        }

        return string.Equals(invoice.CancelledBy, "System", StringComparison.OrdinalIgnoreCase) &&
               invoice.CancellationReason is { } reason &&
               (reason.StartsWith(SupersededReason, StringComparison.OrdinalIgnoreCase) ||
                reason.Equals(CheckoutDetailsChangedReason, StringComparison.OrdinalIgnoreCase) ||
                reason.Equals(ExpiredReason, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Money taken by a gateway and not given back yet. Gift cards are left out: checkout returns those itself.
    /// </summary>
    internal static decimal GetHeldGatewayMoney(IEnumerable<Payment>? payments) =>
        GetHeldMoney((payments ?? [])
            .Where(p => p.PaymentSuccess &&
                        !string.Equals(p.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase)));

    private static decimal GetHeldMoney(IEnumerable<Payment> payments) =>
        payments.Sum(p => p.PaymentType == PaymentType.Payment ? p.Amount : -Math.Abs(p.Amount));

    /// <summary>
    /// Why a basket with these invoices must not be charged again, or null.
    /// </summary>
    internal static PaymentHold? GetPaymentHold(IEnumerable<Invoice> basketInvoices, DateTime nowUtc)
    {
        var invoices = basketInvoices.Where(i => !i.IsDeleted).ToList();
        if (invoices.Any(i => i.IsCancelled && GetHeldGatewayMoney(i.Payments) > 0m))
        {
            return new PaymentHold(PaymentHeldMessage, "checkout.paymentAlreadyReceived", CanPayAnotherWay: false);
        }

        var inFlight = invoices.Where(i => IsAwaitingPayment(i, nowUtc)).ToList();
        if (inFlight.Count == 0)
        {
            return null;
        }

        if (inFlight.Any(PaymentAttempts.IsUnsettled))
        {
            return new PaymentHold(PaymentNeedsCheckMessage, "checkout.paymentNeedsCheck", CanPayAnotherWay: false);
        }

        return inFlight.All(i => InFlightPayment.IsOlderThan(i, PayAnotherWayDelay, nowUtc))
            ? new PaymentHold(PaymentUnconfirmedMessage, "checkout.paymentUnconfirmed", CanPayAnotherWay: true)
            : new PaymentHold(PaymentInFlightMessage, "checkout.paymentInFlight", CanPayAnotherWay: false);
    }

    /// <summary>
    /// Lets the shopper pay again although an earlier payment was never confirmed. Changes nothing when they may not.
    /// </summary>
    /// <returns>The hold that remains, or null.</returns>
    internal static PaymentHold? ReleasePaymentHold(IReadOnlyCollection<Invoice> basketInvoices, DateTime nowUtc)
    {
        var hold = GetPaymentHold(basketInvoices, nowUtc);
        if (hold is not { CanPayAnotherWay: true })
        {
            return hold;
        }

        foreach (var invoice in basketInvoices.Where(i => !i.IsDeleted && IsAwaitingPayment(i, nowUtc)))
        {
            var provider = InFlightPayment.GetProviderAlias(invoice) ?? "the payment provider";
            InFlightPayment.Clear(invoice);
            PaymentAttempts.Release(invoice);
            AddStaffNote(
                invoice,
                $"A payment via {provider} was never confirmed, so the customer chose to pay another way. If it still arrives, this order is paid twice: refund one of the payments.",
                nowUtc);
        }

        return null;
    }

    private static bool IsAwaitingPayment(Invoice invoice, DateTime nowUtc) =>
        (PaymentAttempts.HasUnresolved(invoice) || (!invoice.IsCancelled && CanStillBePaid(invoice))) &&
        UnpaidInvoiceExpirationService.IsWithinPendingAsyncPaymentWindow(invoice, nowUtc);

    /// <summary>
    /// Whether the payment in flight can be for this invoice: nothing was paid by a gateway or by hand yet, or only a part.
    /// A capture in flight is for a payment that is already recorded.
    /// </summary>
    private static bool CanStillBePaid(Invoice invoice) =>
        GetHeldGatewayMoney(invoice.Payments) <= 0m ||
        (!invoice.ExtendedData.ContainsKey(PaymentService.PendingCapturesExtendedDataKey) &&
         GetHeldMoney(invoice.Payments!.Where(p => p.PaymentSuccess)) < invoice.Total);

    /// <summary>
    /// Loads the invoices <see cref="GetPaymentHold"/> needs for a basket. Cancelled ones too: they can be paid.
    /// </summary>
    /// <param name="db">The database context.</param>
    /// <param name="basketId">The basket.</param>
    /// <param name="invoiceIds">Its invoices, from <see cref="GetInvoiceIdsAsync"/> or <see cref="LockInvoicesAsync"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static async Task<List<Invoice>> LoadHoldCandidatesAsync(
        MerchelloDbContext db,
        Guid basketId,
        IReadOnlySet<Guid> invoiceIds,
        CancellationToken cancellationToken) =>
        await LoadEachAsync(
            db.Invoices
                .AsNoTracking()
                .Include(i => i.Payments)
                .Where(i => i.BasketId == basketId && !i.IsDeleted),
            invoiceIds,
            cancellationToken);

    /// <summary>
    /// Loads invoices one by one, by primary key. A query for several of them, or by basket, may read the whole table on
    /// SQL Server. While locks are held that waits for other baskets, and two of those deadlock.
    /// </summary>
    internal static async Task<List<Invoice>> LoadEachAsync(
        IQueryable<Invoice> query,
        IEnumerable<Guid> invoiceIds,
        CancellationToken cancellationToken)
    {
        List<Invoice> invoices = [];
        foreach (var id in invoiceIds)
        {
            if (await query.FirstOrDefaultAsync(i => i.Id == id, cancellationToken) is { } invoice)
            {
                invoices.Add(invoice);
            }
        }

        return invoices;
    }

    /// <summary>
    /// Locks an invoice together with the others of its basket. See <see cref="LockInvoicesAsync"/>.
    /// </summary>
    internal static async Task<HashSet<Guid>> LockInvoiceAndBasketAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        CancellationToken cancellationToken) =>
        await LockInvoicesAsync(db, await GetBasketIdAsync(db, invoiceId, cancellationToken), invoiceId, cancellationToken);

    /// <summary>
    /// Locks the invoices of a basket, always in the same order, before anything else in the write scope. A payment and a
    /// cancellation of the same invoice then run one after the other on every node. Lock a single invoice with
    /// <see cref="OrderRowLock.AcquireInvoiceAsync"/>.
    /// </summary>
    /// <returns>
    /// The locked invoices, to read with <see cref="LoadEachAsync"/>.
    /// </returns>
    internal static async Task<HashSet<Guid>> LockInvoicesAsync(
        MerchelloDbContext db,
        Guid? basketId,
        Guid? invoiceId,
        CancellationToken cancellationToken)
    {
        var invoiceIds = await GetInvoiceIdsAsync(db, basketId, invoiceId, cancellationToken);
        foreach (var id in invoiceIds.Order())
        {
            await OrderRowLock.AcquireInvoiceAsync(db, id, cancellationToken); // Does nothing on SQLite
        }

        return invoiceIds;
    }

    private static Task<Guid?> GetBasketIdAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken cancellationToken) =>
        db.Invoices.Where(i => i.Id == invoiceId).Select(i => i.BasketId).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Reads only the basket index, so it never waits for somebody else's invoice.
    /// </summary>
    internal static async Task<HashSet<Guid>> GetInvoiceIdsAsync(
        MerchelloDbContext db,
        Guid? basketId,
        Guid? invoiceId,
        CancellationToken cancellationToken)
    {
        var ids = basketId is { } id && id != Guid.Empty
            ? await db.Invoices.Where(i => i.BasketId == id).Select(i => i.Id).ToHashSetAsync(cancellationToken)
            : [];
        if (invoiceId is { } extraId)
        {
            ids.Add(extraId);
        }

        return ids;
    }

    /// <summary>
    /// Applies the late payment rules to an invoice that is about to receive <paramref name="payment"/>.
    /// Runs inside the transaction that records the payment, and before the first write in it: on SQL Server two payments
    /// that each read after they have written deadlock. Does nothing for an ordinary first payment.
    /// </summary>
    /// <param name="db">The database context.</param>
    /// <param name="invoiceId">The invoice that is paid.</param>
    /// <param name="payment">The payment.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="heldOrders">Gets the orders that are now on hold, to announce once the transaction commits.</param>
    /// <returns>The stock a reopened invoice needs, to reserve once the transaction commits.</returns>
    internal static async Task<IReadOnlyList<InvoiceService.StockReleaseItem>> ApplyAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        Payment payment,
        ILogger logger,
        CancellationToken cancellationToken,
        List<(Order Order, OrderStatus Before)>? heldOrders = null)
    {
        if (payment.Amount <= 0m ||
            string.Equals(payment.PaymentProviderAlias, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var basketId = await GetBasketIdAsync(db, invoiceId, cancellationToken);
        var relatedIds = await GetInvoiceIdsAsync(db, basketId, invoiceId, cancellationToken);
        var related = await LoadEachAsync(
            db.Invoices.Include(i => i.Payments).Where(i => !i.IsDeleted),
            relatedIds,
            cancellationToken);
        var invoice = related.Single(i => i.Id == invoiceId);
        var others = related.Where(i => i.Id != invoiceId).ToList();
        var otherPaid = others
            .OrderBy(i => i.IsCancelled)
            .FirstOrDefault(i => GetHeldGatewayMoney(i.Payments) > 0m);
        if (!invoice.IsCancelled && otherPaid == null)
        {
            return [];
        }

        var nowUtc = DateTime.UtcNow;
        IReadOnlyList<InvoiceService.StockReleaseItem> neededStock = [];
        var orders = await db.Orders
            .Include(o => o.LineItems)
            .Include(o => o.Shipments)
            .AsSplitQuery()
            .Where(o => o.InvoiceId == invoiceId)
            .ToListAsync(cancellationToken);

        if (invoice.IsCancelled)
        {
            var otherIsLive = others.Any(i => !i.IsCancelled && IsPaidOrConfirmed(i));
            neededStock = WasCancelledByCheckout(invoice) && !otherIsLive
                ? await ReopenOnHoldAsync(db, invoice, orders, others, payment, nowUtc, heldOrders, cancellationToken)
                : KeepCancelled(invoice, payment, nowUtc);
            logger.LogWarning(
                "Payment {TransactionId} via {Provider} arrived for cancelled invoice {InvoiceId}. It is recorded; invoice reopened on hold: {IsReopened}.",
                payment.TransactionId,
                payment.PaymentProviderAlias,
                invoiceId,
                !invoice.IsCancelled);
        }
        else if (otherPaid is { IsCancelled: false })
        {
            // Two open orders for one basket: the one paid last waits for staff so both cannot ship.
            HoldOrders(
                orders.Where(o => o.Status is OrderStatus.Pending or OrderStatus.AwaitingStock or OrderStatus.ReadyToFulfill),
                nowUtc,
                heldOrders);
        }

        if (otherPaid != null)
        {
            AddStaffNote(invoice, DescribePaidTwice(otherPaid), nowUtc);
            AddStaffNote(otherPaid, DescribePaidTwice(invoice), nowUtc);
            logger.LogError(
                "Basket {BasketId} was paid twice: invoices {InvoiceId} and {OtherInvoiceId}. Staff must refund one of them.",
                basketId,
                invoiceId,
                otherPaid.Id);
        }

        return neededStock;
    }

    /// <summary>
    /// Saves which reopened lines could not reserve stock, and tells staff. Runs after the reservations, which must
    /// stay outside the payment transaction.
    /// </summary>
    /// <returns>
    /// Lines that did reserve stock although staff have cancelled their order since. The cancellation could not give that
    /// stock back, so the caller must.
    /// </returns>
    internal static async Task<IReadOnlySet<Guid>> SaveUnclaimedStockAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        IReadOnlyDictionary<Guid, string> shortages,
        CancellationToken cancellationToken)
    {
        await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, cancellationToken);
        var invoice = await db.Invoices
            .Include(i => i.Orders!)
                .ThenInclude(o => o.LineItems)
            .Include(i => i.Orders!)
                .ThenInclude(o => o.Shipments)
            .AsSplitQuery()
            .FirstAsync(i => i.Id == invoiceId, cancellationToken);
        HashSet<Guid> reservedForCancelledOrders = [];
        foreach (var order in invoice.Orders ?? [])
        {
            if (order.Status == OrderStatus.Cancelled)
            {
                reservedForCancelledOrders.UnionWith(UnreservedStock.Get(order).Keys.Where(id => !shortages.ContainsKey(id)));
                continue;
            }

            var unreserved = UnreservedStock.Get(order);
            foreach (var line in (order.LineItems ?? []).Where(li => unreserved.ContainsKey(li.Id) && !shortages.ContainsKey(li.Id)))
            {
                // A reservation from backorder capacity waits its turn, like at checkout.
                if (await OrderStock.IsBackorderedAsync(db, order, line, cancellationToken))
                {
                    line.ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
                }
                else
                {
                    line.ExtendedData.Remove(Constants.ExtendedDataKeys.IsBackorder);
                }
            }

            UnreservedStock.Set(order, unreserved.Where(unit => shortages.ContainsKey(unit.Key)));
        }

        invoice.Notes.RemoveAll(n => n.Description?.StartsWith(StockNotReservedNote, StringComparison.Ordinal) == true);
        var lines = (invoice.Orders ?? [])
            .Where(o => o.Status != OrderStatus.Cancelled)
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => shortages.ContainsKey(li.Id))
            .Select(li => $"{li.Name} x {li.Quantity} ({shortages[li.Id].TrimEnd('.')})")
            .ToList();
        if (lines.Count > 0)
        {
            AddStaffNote(
                invoice,
                $"Not enough stock for the reopened order: {string.Join("; ", lines)}. Nothing is reserved for these items. Restock them or refund the customer before you release the order.",
                DateTime.UtcNow);
        }

        await db.SaveChangesAsync(cancellationToken);
        return reservedForCancelledOrders;
    }

    /// <summary>
    /// Whether the order was put on hold because of a late or second payment, now or earlier.
    /// </summary>
    internal static bool WasHeldForLatePayment(Order order) => order.ExtendedData.ContainsKey(LatePaymentHoldKey);

    /// <summary>
    /// Whether the order waits for staff because of a late or second payment, so nothing may start from it yet.
    /// </summary>
    internal static bool IsHeldForLatePayment(Order order) =>
        order.Status == OrderStatus.OnHold && WasHeldForLatePayment(order);

    /// <summary>
    /// Whether staff have just let an order go on that waited because of a late or second payment.
    /// </summary>
    internal static bool IsReleaseOfLatePaymentHold(OrderStatusChangedNotification notification) =>
        notification.OldStatus == OrderStatus.OnHold &&
        notification.NewStatus is not (OrderStatus.OnHold or OrderStatus.Cancelled) &&
        WasHeldForLatePayment(notification.Order);

    private static async Task<IReadOnlyList<InvoiceService.StockReleaseItem>> ReopenOnHoldAsync(
        MerchelloDbContext db,
        Invoice invoice,
        List<Order> orders,
        List<Invoice> others,
        Payment payment,
        DateTime nowUtc,
        List<(Order Order, OrderStatus Before)>? heldOrders,
        CancellationToken cancellationToken)
    {
        var reason = invoice.CancellationReason;
        var reopenedOrders = orders.Where(o => o.Status == OrderStatus.Cancelled).ToList();
        List<InvoiceService.StockReleaseItem> neededStock = [];
        foreach (var order in reopenedOrders)
        {
            // Ask for exactly what cancelling the order gave back. Nothing counts as reserved until it is.
            UnreservedStock.Set(order, []);

            // A parcel that left after the cancellation took nothing from stock. Its goods are gone, so they need none now.
            var goods = await OrderGoods.LoadAsync(db, order, cancellationToken);
            FulfilmentService.SaveQuantities(order, FulfilmentService.ReleasedQuantitiesExtendedDataKey, goods.GetNotTaken());
            goods = goods.Refresh();
            neededStock.AddRange(goods.GetReservations().Select(item =>
                new InvoiceService.StockReleaseItem(item.ProductId, order.WarehouseId, item.Quantity, order.Id, item.LineId)));
            UnreservedStock.Set(order, goods.GetReservedUnits());
        }

        invoice.IsCancelled = false;
        invoice.DateCancelled = null;
        invoice.CancellationReason = null;
        invoice.CancelledBy = null;
        invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.CancelledByExpirationJob);
        invoice.ExtendedData[Constants.ExtendedDataKeys.LatePaymentAfterExpiration] = true;
        MarkReceived(invoice, nowUtc);
        HoldOrders(reopenedOrders, nowUtc, heldOrders);

        var note = $"{DescribePayment(payment)} was confirmed after this invoice was cancelled ({TrimReason(reason)}). " +
                   "The invoice is open again and its orders are on hold. Check the address, items, stock and balance due before you release them.";
        if (others.Where(i => !i.IsCancelled).MaxBy(i => i.DateCreated) is { } newer)
        {
            note += $" The shopper also started invoice {newer.InvoiceNumber} for the same basket, which may show what they changed.";
        }

        AddStaffNote(invoice, note, nowUtc);
        if (neededStock.Count > 0)
        {
            // Saved with the payment and replaced once the stock is reserved, so staff know even if the server stops here
            var lineIds = neededStock.Select(item => item.LineItemId).ToHashSet();
            var lines = reopenedOrders
                .SelectMany(o => o.LineItems ?? [])
                .Where(li => lineIds.Contains(li.Id))
                .Select(li => $"{li.Name} x {li.Quantity}");
            AddStaffNote(invoice, $"{StockNotReservedNote} {string.Join("; ", lines)}. Check the stock before you release the order.", nowUtc);
        }

        return neededStock;
    }

    private static IReadOnlyList<InvoiceService.StockReleaseItem> KeepCancelled(Invoice invoice, Payment payment, DateTime nowUtc)
    {
        MarkReceived(invoice, nowUtc);
        AddStaffNote(
            invoice,
            $"{DescribePayment(payment)} was confirmed after this invoice was cancelled ({TrimReason(invoice.CancellationReason)}). " +
            "The payment is recorded, but the invoice stays cancelled and nothing will ship. Refund it, or create a new order if the customer still wants the goods.",
            nowUtc);
        return [];
    }

    private static bool IsPaidOrConfirmed(Invoice invoice) =>
        GetHeldGatewayMoney(invoice.Payments) > 0m ||
        !string.IsNullOrWhiteSpace(invoice.PurchaseOrder) ||
        invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished);

    private static void HoldOrders(IEnumerable<Order> orders, DateTime nowUtc, List<(Order Order, OrderStatus Before)>? heldOrders)
    {
        foreach (var order in orders)
        {
            heldOrders?.Add((order, order.Status));
            OrderHoldState.SetStatus(order, OrderStatus.OnHold);
            order.ExtendedData[LatePaymentHoldKey] = true;
            order.CancellationReason = null;
            order.CancelledDate = null;
            order.DateUpdated = nowUtc;
        }
    }

    private static void MarkReceived(Invoice invoice, DateTime nowUtc)
    {
        invoice.ExtendedData[Constants.ExtendedDataKeys.LatePaymentReceivedUtc] = nowUtc.ToString("O");
        InFlightPayment.Clear(invoice);
    }

    private static void AddStaffNote(Invoice invoice, string description, DateTime nowUtc)
    {
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = nowUtc,
            Author = "System",
            VisibleToCustomer = false,
            Description = description
        });
        invoice.DateUpdated = nowUtc;
    }

    private static string DescribePayment(Payment payment) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"A payment of {payment.Amount} {payment.CurrencyCode} via {payment.PaymentProviderAlias} ({payment.TransactionId})");

    private static string DescribePaidTwice(Invoice other) =>
        $"The same basket was paid twice: on this invoice and on {other.InvoiceNumber}. Check which order the customer wants, then refund the other payment.";

    private static string TrimReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? "no reason given" : reason.Trim().TrimEnd('.');
}
