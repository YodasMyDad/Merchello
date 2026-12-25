using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The one place that decides how a status change made outside the invoice service is announced. The rule: a real change
/// is published once, after it is committed. Changes that older versions did not announce tell integrations and staff,
/// but not the customer, so that an upgrade does not start emails a store never sent.
/// </summary>
internal static class OrderStatusChangePublisher
{
    /// <summary>
    /// Set in the notification's state when the fulfilment provider itself cancelled the order, so that the
    /// cancellation is not sent back to it.
    /// </summary>
    public const string CancelledByProviderStateKey = "CancelledByFulfilmentProvider";

    // Every handler runs even when the caller's request ends: the change is already committed.
    public static Task PublishAsync(
        IMerchelloNotificationPublisher? publisher,
        Order order,
        OrderStatus oldStatus,
        OrderStatus newStatus,
        OrderStatusChangeSource source)
    {
        if (publisher == null || oldStatus == newStatus)
        {
            return Task.CompletedTask;
        }

        var isNew = !WasAnnouncedBefore(source, oldStatus);
        var notification = new OrderStatusChangedNotification(
            order, oldStatus, newStatus, isNew ? GetReason(source, newStatus) : null)
        {
            SuppressCustomerMessages = isNew
        };
        if (source == OrderStatusChangeSource.FulfilmentStatus && newStatus == OrderStatus.Cancelled)
        {
            notification.State[CancelledByProviderStateKey] = true;
        }

        return publisher.PublishAsync(notification, CancellationToken.None);
    }

    /// <summary>
    /// Announces several committed changes. A failure is logged and never undoes or hides the work that made them.
    /// </summary>
    public static async Task PublishAllAsync(
        IMerchelloNotificationPublisher? publisher,
        IReadOnlyCollection<(Order Order, OrderStatus Before)> changes,
        OrderStatusChangeSource source,
        ILogger logger)
    {
        foreach (var (order, before) in changes)
        {
            try
            {
                await PublishAsync(publisher, order, before, order.Status, source);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to announce that order {OrderId} changed from {OldStatus} to {NewStatus}",
                    order.Id, before, order.Status);
            }
        }
    }

    // To email customers about one of these changes as well, answer true for its source.
    private static bool WasAnnouncedBefore(OrderStatusChangeSource source, OrderStatus oldStatus) => source switch
    {
        OrderStatusChangeSource.FulfilmentStatus => true,
        OrderStatusChangeSource.FulfilmentSubmission => oldStatus == OrderStatus.OnHold,
        OrderStatusChangeSource.Shipment => oldStatus == OrderStatus.OnHold,
        _ => false
    };

    // Shown on the timeline and sent in the order.status_changed webhook, where it tells integrators what happened.
    private static string? GetReason(OrderStatusChangeSource source, OrderStatus newStatus) => source switch
    {
        OrderStatusChangeSource.FulfilmentSubmission => newStatus == OrderStatus.FulfilmentFailed
            ? "The fulfilment provider did not accept the order"
            : "Sent to the fulfilment provider",
        OrderStatusChangeSource.FulfilmentNotSent => "The order could not be sent to the fulfilment provider",
        OrderStatusChangeSource.Shipment => "Shipments changed",
        OrderStatusChangeSource.Expiry => "Expired unpaid checkout invoice",
        OrderStatusChangeSource.Superseded => "Replaced by a newer checkout attempt",
        OrderStatusChangeSource.DraftOrderChanged => "Staff changed the draft order or made the order themselves",
        OrderStatusChangeSource.Resync => "Updated from the source store",
        OrderStatusChangeSource.LatePayment => "A late or second payment came in",
        _ => null
    };
}
