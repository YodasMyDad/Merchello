using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Remembers on an order that it was due to be sent after payment, and that something failed before the provider was
/// asked. Staff see it, and the retry job sends the order. An order without this record is never sent by the job just
/// because it is paid: it may wait for a reason, or be older than this record. The same record says that a full refund
/// has stopped the job, also for an order that the provider was asked to take.
/// </summary>
internal static class UnsentOrder
{
    // For an order that no attempt was started for: the status it had, so that the job can see whether staff started to
    // process it themselves. After a full refund "Refunded" comes before it, or stands alone when an attempt was started.
    private const string Key = "Fulfilment:NotSent";
    private const string Refunded = "Refunded";

    // Comes after the text that the order had, which is needed again when the refund fails.
    private const string RefundNote = " (The order was refunded in full, so Merchello does not ";

    public static bool IsRecorded(Order order) => order.ExtendedData.ContainsKey(Key);

    /// <summary>Whether no attempt was ever started for the order.</summary>
    public static bool WasNeverStarted(Order order) => Get(order).Status != null && !WasStarted(order);

    /// <summary>Whether the retry job may still send the order. The caller has checked for a hold, a cancellation and shipments.</summary>
    public static bool IsForTheJob(Order order) =>
        Get(order) is { IsRefunded: false, Status: { } status } &&
        (order.Status is OrderStatus.Pending or OrderStatus.ReadyToFulfill || status == order.Status.ToString());

    /// <summary>Whether the order was refunded in full, so that only staff may still send it.</summary>
    public static bool IsStoppedByRefund(Order order) => Get(order).IsRefunded;

    /// <summary>Call it when an attempt starts: from then on the attempt itself is recorded.</summary>
    public static void Forget(Order order) => order.ExtendedData.Remove(Key);

    /// <summary>
    /// Call it when an order was cancelled, sent or completed: nobody is going to send it any more. What the provider
    /// answered, and that it may have the order, stays.
    /// </summary>
    public static void Close(Order order)
    {
        if (!IsRecorded(order))
        {
            return;
        }

        if (WasNeverStarted(order))
        {
            Clear(order);
        }
        else
        {
            Forget(order);
            order.FulfilmentErrorMessage = WithoutRefundNote(order.FulfilmentErrorMessage);
        }
    }

    /// <summary>
    /// Records a failure, unless an attempt was started after all or the order may not be sent. Returns the order and the
    /// status it had, or null when nothing was recorded.
    /// </summary>
    public static async Task<(Order Order, OrderStatus Before)?> RecordAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        Guid orderId,
        string providerName,
        int maxAttempts,
        string? reason = null)
    {
        using var scope = scopes.CreateScope();
        var recorded = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);
            var order = await db.Orders
                .Include(o => o.Invoice)
                .Include(o => o.LineItems)
                .FirstOrDefaultAsync(o => o.Id == orderId);
            if (order == null || !CanRecord(order) || await HasShipmentAsync(db, orderId, CancellationToken.None))
            {
                return ((Order, OrderStatus)?)null;
            }

            var before = order.Status;
            order.ExtendedData[Key] = before.ToString();
            order.ExtendedData[FulfilmentRefusal.ExtendedDataKey] = true; // The provider certainly does not have it.
            order.FulfilmentRetryCount++;
            order.DateUpdated = DateTime.UtcNow;
            var isLast = order.FulfilmentRetryCount >= maxAttempts;
            order.FulfilmentErrorMessage = $"{Describe(providerName, reason)}{WhatIsNext(isLast)}";
            if (isLast)
            {
                await OrderHoldState.SetStatusAsync(db, order, OrderStatus.FulfilmentFailed);
            }

            await db.SaveChangesAsync();
            return (order, before);
        });
        scope.Complete();
        return recorded;
    }

    /// <summary>
    /// Stops the automatic sending of an order that was refunded in full, and tells staff. Returns null when the order
    /// was changed or sent after <paramref name="seen"/> was read, or is not refunded any more.
    /// </summary>
    public static async Task<Order?> StopAfterRefundAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        IPaymentService payments,
        Order seen,
        string providerName,
        CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var stopped = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            await OrderRowLock.AcquireAsync(db, seen.Id, ct);
            var order = await db.Orders
                .Include(o => o.Invoice)
                .Include(o => o.LineItems)
                .FirstOrDefaultAsync(o => o.Id == seen.Id, ct);
            if (order == null ||
                order.DateUpdated != seen.DateUpdated ||
                !string.IsNullOrEmpty(order.FulfilmentProviderReference) ||
                !await IsRefundedAsync(db, payments, order, ct))
            {
                return null;
            }

            if (IsStoppedByRefund(order))
            {
                return order;
            }

            var isNew = !WasNeverStarted(order) && CanRecord(order) && !await HasShipmentAsync(db, order.Id, ct);
            var mayHaveArrived = UnclearSubmission.MayHaveArrived(order);
            if (UnclearSubmission.IsUnfinished(order))
            {
                order.ExtendedData[UnclearSubmission.ExtendedDataKey] = true;
                order.FulfilmentErrorMessage = UnclearSubmission.Describe(providerName, error: null);
            }

            if (!isNew && string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage))
            {
                return order; // It was not going to be sent, for example because there is nothing to ship.
            }

            if (isNew || WasNeverStarted(order))
            {
                order.ExtendedData[Key] = $"{Refunded}:{Get(order).Status ?? order.Status.ToString()}";
                order.FulfilmentErrorMessage = Describe(providerName);
            }
            else
            {
                order.ExtendedData[Key] = Refunded;
            }

            if (!mayHaveArrived)
            {
                // An order from an older version is only known to be refused by its error text, which gets longer now.
                order.ExtendedData[FulfilmentRefusal.ExtendedDataKey] = true;
            }

            order.FulfilmentErrorMessage += RefundNote + (mayHaveArrived
                ? $"send it again. Ask {providerName} to cancel it, if they have it.)"
                : "try again. You can still send it with Retry Fulfilment.)");
            order.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return order;
        });
        scope.Complete();
        return stopped;
    }

    /// <summary>
    /// The full refund of a stopped order failed, so the customer has paid for it. It is tried again as before the refund.
    /// One that may be at the provider still waits until somebody has asked. Returns false when it stays as it is.
    /// </summary>
    public static async Task<bool> ResumeAfterFailedRefundAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        IPaymentService payments,
        Guid orderId,
        int maxAttempts)
    {
        using var scope = scopes.CreateScope();
        var isResumed = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);
            var order = await db.Orders.Include(o => o.Invoice).FirstOrDefaultAsync(o => o.Id == orderId);
            if (order == null || !IsStoppedByRefund(order) || await IsRefundedAsync(db, payments, order, CancellationToken.None))
            {
                return false;
            }

            order.FulfilmentErrorMessage = WithoutRefundNote(order.FulfilmentErrorMessage);
            if (WasNeverStarted(order))
            {
                order.ExtendedData[Key] = Get(order).Status!;
                order.FulfilmentErrorMessage += WhatIsNext(
                    isLast: order.FulfilmentRetryCount >= maxAttempts || order.Status == OrderStatus.FulfilmentFailed);
            }
            else
            {
                Forget(order);
            }

            order.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return true;
        });
        scope.Complete();
        return isResumed;
    }

    /// <summary>
    /// Removes the record from an order that now waits for another reason, for example because it is not paid any more.
    /// Returns false when there was none, or when an attempt was started in the meantime.
    /// </summary>
    public static async Task<bool> RemoveAsync(IEFCoreScopeProvider<MerchelloDbContext> scopes, Guid orderId)
    {
        using var scope = scopes.CreateScope();
        var isRemoved = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);
            var order = await db.Orders.FirstOrDefaultAsync(o => o.Id == orderId);
            if (order == null || !WasNeverStarted(order))
            {
                return false;
            }

            Clear(order);
            order.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return true;
        });
        scope.Complete();
        return isRemoved;
    }

    /// <summary>
    /// Whether somebody already sends goods of this order, so that a provider would send them a second time. Call it after
    /// <see cref="OrderRowLock"/>: a new shipment is saved under the same lock.
    /// </summary>
    public static Task<bool> HasShipmentAsync(MerchelloDbContext db, Guid orderId, CancellationToken ct) =>
        db.Shipments.AnyAsync(s => s.OrderId == orderId && s.Status != ShipmentStatus.Cancelled, ct);

    private static async Task<bool> IsRefundedAsync(MerchelloDbContext db, IPaymentService payments, Order order, CancellationToken ct) =>
        payments.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = await OrderHoldState.GetPaymentsPastLocks(db, order.InvoiceId).AsNoTracking().ToListAsync(ct),
            InvoiceTotal = order.Invoice?.Total ?? 0m,
            CurrencyCode = order.Invoice?.CurrencyCode ?? string.Empty
        }).Status == InvoicePaymentStatus.Refunded;

    private static (bool IsRefunded, string? Status) Get(Order order)
    {
        if (!order.ExtendedData.TryGetValue(Key, out var recorded) || recorded.UnwrapJsonElement()?.ToString() is not { } value)
        {
            return (false, null);
        }

        return value.StartsWith(Refunded, StringComparison.Ordinal)
            ? (true, value.Length > Refunded.Length ? value[(Refunded.Length + 1)..] : null)
            : (false, value);
    }

    private static void Clear(Order order)
    {
        Forget(order);
        order.ExtendedData.Remove(FulfilmentRefusal.ExtendedDataKey);
        order.FulfilmentErrorMessage = null;
        order.FulfilmentRetryCount = 0;
    }

    private static bool CanRecord(Order order) =>
        !WasStarted(order) &&
        // An error from an earlier attempt already shows the order to staff, and may mean that the provider has it.
        (WasNeverStarted(order) || (string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage) && order.FulfilmentRetryCount == 0)) &&
        order.FulfillmentType != ShipmentType.LocalPickup &&
        order.Status is OrderStatus.Pending or OrderStatus.ReadyToFulfill or OrderStatus.Processing or OrderStatus.FulfilmentFailed &&
        order.Invoice is not ({ IsCancelled: true } or { IsDeleted: true }) &&
        order.LineItems?.Any(FulfilmentService.IsShippableLineItem) == true;

    // Only an attempt sets the provider configuration on an order.
    private static bool WasStarted(Order order) =>
        order.FulfilmentProviderConfigurationId.HasValue ||
        !string.IsNullOrEmpty(order.FulfilmentProviderReference) ||
        SubmissionAttempt.IsAnyRunning(order);

    private static string Describe(string providerName, string? reason = null) =>
        $"This order was not sent to {providerName}. {reason ?? $"Something failed in Merchello before {providerName} was asked."}";

    private static string WhatIsNext(bool isLast) => isLast
        ? " Merchello has stopped trying. Send it with Retry Fulfilment."
        : " Merchello tries again, unless you start to process the order yourself. You can also send it now with Retry Fulfilment.";

    private static string? WithoutRefundNote(string? text) =>
        text?.LastIndexOf(RefundNote, StringComparison.Ordinal) is >= 0 and var start ? text[..start] : text;
}
