using System.Collections.Concurrent;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Notifications.Handlers;

/// <summary>
/// Internal handler that automatically adds timeline entries to invoices when changes occur.
/// This demonstrates dogfooding the notification system for internal Merchello functionality.
/// </summary>
[NotificationHandlerPriority(2000)] // Run late: internal timeline logging, before email/webhook dispatch
public class InvoiceTimelineHandler(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICurrencyService currencyService,
    ILogger<InvoiceTimelineHandler> logger)
    : INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<OrderCustomStatusChangedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<PaymentVoidedNotification>,
      INotificationAsyncHandler<PaymentFailedNotification>,
      INotificationAsyncHandler<PaymentDisputeOpenedNotification>,
      INotificationAsyncHandler<PaymentDisputeResolvedNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<ReturnRequestedNotification>,
      INotificationAsyncHandler<ReturnApprovedNotification>,
      INotificationAsyncHandler<ReturnRejectedNotification>,
      INotificationAsyncHandler<ReturnReceivedNotification>,
      INotificationAsyncHandler<ReturnRefundedNotification>,
      INotificationAsyncHandler<ReturnStatusChangedNotification>
{
    private static readonly ConcurrentDictionary<Guid, RefCountedSemaphore> InvoiceLocks = new();
    private static readonly object InvoiceLockGate = new();

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var order = notification.Order;
            var description = $"Order status changed from {notification.OldStatus} to {notification.NewStatus}";

            if (!string.IsNullOrWhiteSpace(notification.Reason))
            {
                description += $": {notification.Reason}";
            }

            await AddTimelineEntryAsync(order.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle OrderStatusChangedNotification timeline entry");
        }
    }

    public async Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var order = notification.Order;
            var previousLabel = notification.PreviousStatus?.Name ?? "None";
            var newLabel = notification.NewStatus?.Name ?? "None";
            var description = $"Custom order status changed from {previousLabel} to {newLabel}";

            foreach (var reason in new[] { notification.Reason, notification.StaffReason }.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                description += $": {reason}";
            }

            await AddTimelineEntryAsync(order.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle OrderCustomStatusChangedNotification timeline entry");
        }
    }

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var shipment = notification.Shipment;
            var itemCount = shipment.LineItems?
                .Where(li => li.LineItemType != LineItemType.Discount)
                .Sum(li => li.Quantity) ?? 0;

            var description = $"Shipment created with {itemCount} item(s)";

            if (!string.IsNullOrWhiteSpace(shipment.Carrier))
            {
                description += $" via {shipment.Carrier}";
            }

            if (!string.IsNullOrWhiteSpace(shipment.TrackingNumber))
            {
                description += $" (Tracking: {shipment.TrackingNumber})";
            }

            // Get the invoice ID from the order
            Guid invoiceId;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                invoiceId = await scope.ExecuteWithContextAsync(async db =>
                    await db.Orders
                        .AsNoTracking()
                        .Where(o => o.Id == shipment.OrderId)
                        .Select(o => o.InvoiceId)
                        .FirstOrDefaultAsync(cancellationToken));
                scope.Complete();
            }

            if (invoiceId != Guid.Empty)
            {
                await AddTimelineEntryAsync(invoiceId, description, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // Don't let timeline failures break shipment creation
            logger.LogWarning(ex, "Failed to handle ShipmentCreatedNotification timeline entry for Order {OrderId}", notification.Shipment.OrderId);
        }
    }

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (notification.NewStatus is not (ShipmentStatus.ReadyForPickup or ShipmentStatus.PickedUp))
            {
                return;
            }

            var shipment = notification.Shipment;
            var description = notification.NewStatus switch
            {
                ShipmentStatus.ReadyForPickup => "Pickup order marked ready for collection",
                ShipmentStatus.PickedUp => BuildPickedUpTimelineDescription(shipment),
                _ => null
            };

            if (string.IsNullOrWhiteSpace(description))
            {
                return;
            }

            var invoiceId = shipment.Order?.InvoiceId ?? Guid.Empty;
            if (invoiceId == Guid.Empty)
            {
                using var scope = efCoreScopeProvider.CreateScope();
                invoiceId = await scope.ExecuteWithContextAsync(async db =>
                    await db.Orders
                        .AsNoTracking()
                        .Where(o => o.Id == shipment.OrderId)
                        .Select(o => o.InvoiceId)
                        .FirstOrDefaultAsync(cancellationToken));
                scope.Complete();
            }

            if (invoiceId != Guid.Empty)
            {
                await AddTimelineEntryAsync(invoiceId, description, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle ShipmentStatusChangedNotification timeline entry for Shipment {ShipmentId}", notification.Shipment.Id);
        }
    }

    private static string BuildPickedUpTimelineDescription(Shipping.Models.Shipment shipment)
    {
        var description = "Pickup order collected by customer";
        if (!string.IsNullOrWhiteSpace(shipment.PickedUpBy))
        {
            description += $" ({shipment.PickedUpBy})";
        }
        if (!string.IsNullOrWhiteSpace(shipment.PickupConfirmedByUser))
        {
            description += $" — confirmed by {shipment.PickupConfirmedByUser}";
        }
        return description;
    }

    public async Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var payment = notification.Payment;
            var formattedAmount = currencyService.FormatAmount(payment.Amount, payment.CurrencyCode);

            var description = !payment.PaymentSuccess
                ? $"Payment of {formattedAmount} failed"
                : payment.CaptureStatus == PaymentCaptureStatus.Authorized
                    ? $"Payment of {formattedAmount} authorized (awaiting capture)"
                    : $"Payment of {formattedAmount} received";

            if (!string.IsNullOrWhiteSpace(payment.PaymentProviderAlias))
            {
                description += $" via {payment.PaymentProviderAlias}";
            }

            await AddTimelineEntryAsync(payment.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle PaymentCreatedNotification timeline entry");
        }
    }

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var refund = notification.RefundPayment;
            var formattedAmount = currencyService.FormatAmount(notification.RefundAmount, refund.CurrencyCode);
            var description = $"Refund of {formattedAmount} processed";

            if (!string.IsNullOrWhiteSpace(notification.RefundReason))
            {
                description += $": {notification.RefundReason}";
            }

            await AddTimelineEntryAsync(refund.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle PaymentRefundedNotification timeline entry");
        }
    }

    public async Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var payment = notification.Payment;
            var formattedAmount = currencyService.FormatAmount(notification.CapturedAmount, payment.CurrencyCode);
            var description = $"Payment of {formattedAmount} captured";
            if (!string.IsNullOrWhiteSpace(payment.PaymentProviderAlias))
            {
                description += $" via {payment.PaymentProviderAlias}";
            }

            await AddTimelineEntryAsync(payment.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle PaymentCapturedNotification timeline entry");
        }
    }

    public async Task HandleAsync(PaymentVoidedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var payment = notification.Payment;
            var amount = payment.AuthorizedAmount ?? payment.Amount;
            var formattedAmount = currencyService.FormatAmount(amount, payment.CurrencyCode);
            var description = $"Payment authorization of {formattedAmount} voided";
            if (!string.IsNullOrWhiteSpace(notification.Reason))
            {
                description += $": {notification.Reason}";
            }

            await AddTimelineEntryAsync(payment.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle PaymentVoidedNotification timeline entry");
        }
    }

    public async Task HandleAsync(PaymentFailedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!notification.InvoiceId.HasValue)
            {
                return;
            }

            var verb = notification.IsCancelled ? "cancelled" : "failed";
            var description = $"Payment {verb} via {notification.ProviderAlias}";
            if (!string.IsNullOrWhiteSpace(notification.TransactionId))
            {
                description += $" ({notification.TransactionId})";
            }

            if (!string.IsNullOrWhiteSpace(notification.Reason))
            {
                description += $": {notification.Reason}";
            }

            await AddTimelineEntryAsync(notification.InvoiceId.Value, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle PaymentFailedNotification timeline entry");
        }
    }

    public async Task HandleAsync(PaymentDisputeOpenedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var payment = notification.Payment;
            var description = $"Dispute opened ({notification.DisputeId})";
            if (notification.Amount.HasValue)
            {
                description += $" for {currencyService.FormatAmount(notification.Amount.Value, payment.CurrencyCode)}";
            }

            if (!string.IsNullOrWhiteSpace(notification.Reason))
            {
                description += $": {notification.Reason}";
            }

            await AddTimelineEntryAsync(payment.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle PaymentDisputeOpenedNotification timeline entry");
        }
    }

    public async Task HandleAsync(PaymentDisputeResolvedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var payment = notification.Payment;
            var description = $"Dispute resolved ({notification.DisputeId})";
            if (!string.IsNullOrWhiteSpace(notification.Outcome))
            {
                description += $" — {notification.Outcome}";
            }

            await AddTimelineEntryAsync(payment.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle PaymentDisputeResolvedNotification timeline entry");
        }
    }

    public async Task HandleAsync(ReturnRequestedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var ret = notification.Return;
            var itemCount = ret.LineItems?.Sum(li => li.QuantityRequested) ?? 0;
            var description = $"Return {ret.RmaNumber} requested ({ret.ReturnType}, {itemCount} item(s))";
            await AddTimelineEntryAsync(ret.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle ReturnRequestedNotification timeline entry");
        }
    }

    public async Task HandleAsync(ReturnApprovedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var ret = notification.Return;
            var description = $"Return {ret.RmaNumber} approved";
            if (!string.IsNullOrWhiteSpace(ret.ApprovedBy))
            {
                description += $" by {ret.ApprovedBy}";
            }

            await AddTimelineEntryAsync(ret.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle ReturnApprovedNotification timeline entry");
        }
    }

    public async Task HandleAsync(ReturnRejectedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var ret = notification.Return;
            var description = $"Return {ret.RmaNumber} rejected: {notification.RejectionReason}";
            await AddTimelineEntryAsync(ret.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle ReturnRejectedNotification timeline entry");
        }
    }

    public async Task HandleAsync(ReturnReceivedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var ret = notification.Return;
            var receivedQty = ret.LineItems?.Sum(li => li.QuantityReceived) ?? 0;
            var description = $"Return {ret.RmaNumber} received ({receivedQty} item(s) inspected)";
            await AddTimelineEntryAsync(ret.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle ReturnReceivedNotification timeline entry");
        }
    }

    public async Task HandleAsync(ReturnRefundedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var ret = notification.Return;
            var formattedAmount = currencyService.FormatAmount(notification.RefundAmount, ret.CurrencyCode);
            var description = ret.ReturnType switch
            {
                ReturnType.StoreCredit => $"Return {ret.RmaNumber} settled via store credit ({formattedAmount})",
                ReturnType.Exchange => notification.RefundAmount > 0m
                    ? $"Return {ret.RmaNumber} settled as exchange with {formattedAmount} refund"
                    : $"Return {ret.RmaNumber} settled as exchange",
                _ => $"Return {ret.RmaNumber} refunded ({formattedAmount})"
            };

            await AddTimelineEntryAsync(ret.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle ReturnRefundedNotification timeline entry");
        }
    }

    public async Task HandleAsync(ReturnStatusChangedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            // Dedicated handlers already log Approved, Rejected, Received, and Completed/Refunded transitions
            if (notification.NewStatus is not (ReturnStatus.InTransit or ReturnStatus.Cancelled or ReturnStatus.Pending or ReturnStatus.Processing))
            {
                return;
            }

            var ret = notification.Return;
            var description = $"Return {ret.RmaNumber} status changed from {notification.OldStatus} to {notification.NewStatus}";
            if (!string.IsNullOrWhiteSpace(notification.Reason))
            {
                description += $": {notification.Reason}";
            }

            await AddTimelineEntryAsync(ret.InvoiceId, description, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to handle ReturnStatusChangedNotification timeline entry");
        }
    }

    private async Task AddTimelineEntryAsync(Guid invoiceId, string description, CancellationToken cancellationToken)
    {
        try
        {
            // Serialize read-modify-write on Invoice.Notes JSON per invoice to prevent lost timeline updates
            using var invoiceLock = await AcquireInvoiceLockAsync(invoiceId, cancellationToken);

            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
                if (invoice == null)
                {
                    logger.LogWarning("Could not add timeline entry - Invoice {InvoiceId} not found", invoiceId);
                    return false;
                }

                invoice.Notes ??= [];
                invoice.Notes.Add(new InvoiceNote
                {
                    DateCreated = DateTime.UtcNow,
                    Author = "System",
                    Description = description,
                    VisibleToCustomer = false
                });

                invoice.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();

            logger.LogDebug("Added timeline entry for Invoice {InvoiceId}: {Description}", invoiceId, description);
        }
        catch (Exception ex)
        {
            // Don't let timeline failures break the main operation
            logger.LogWarning(ex, "Failed to add timeline entry for Invoice {InvoiceId}: {Description}", invoiceId, description);
        }
    }

    private static async Task<IDisposable> AcquireInvoiceLockAsync(Guid invoiceId, CancellationToken ct)
    {
        RefCountedSemaphore entry;
        lock (InvoiceLockGate)
        {
            if (!InvoiceLocks.TryGetValue(invoiceId, out entry!))
            {
                entry = new RefCountedSemaphore();
                InvoiceLocks[invoiceId] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct);
        }
        catch
        {
            ReleaseInvoiceLock(invoiceId, entry, releaseSemaphore: false);
            throw;
        }

        return new InvoiceLockReleaser(invoiceId, entry);
    }

    private static void ReleaseInvoiceLock(Guid invoiceId, RefCountedSemaphore entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        bool shouldDispose;
        lock (InvoiceLockGate)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 &&
                InvoiceLocks.TryGetValue(invoiceId, out var current) &&
                ReferenceEquals(current, entry))
            {
                InvoiceLocks.TryRemove(invoiceId, out _);
                shouldDispose = true;
            }
            else
            {
                shouldDispose = false;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }

    private sealed class RefCountedSemaphore
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class InvoiceLockReleaser(Guid invoiceId, RefCountedSemaphore entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                ReleaseInvoiceLock(invoiceId, entry, releaseSemaphore: true);
            }
        }
    }
}
