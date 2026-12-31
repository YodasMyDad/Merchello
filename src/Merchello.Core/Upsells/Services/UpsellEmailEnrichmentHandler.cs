using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Notification handler that enriches order, invoice, and payment notifications with upsell suggestions
/// for email templates. Runs at priority 2050 (before EmailNotificationHandler at 2100).
/// </summary>
[NotificationHandlerPriority(2050)]
public class UpsellEmailEnrichmentHandler(
    IUpsellEngine upsellEngine,
    ILogger<UpsellEmailEnrichmentHandler> logger)
    : INotificationAsyncHandler<OrderCreatedNotification>,
      INotificationAsyncHandler<InvoiceSavedNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>
{
    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct) =>
        EnrichAsync(notification, notification.Order.InvoiceId, ct);

    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken ct) =>
        EnrichAsync(notification, notification.Invoice.Id, ct);

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
    {
        if (!notification.Payment.PaymentSuccess || notification.Payment.PaymentType != PaymentType.Payment)
        {
            return Task.CompletedTask;
        }

        return EnrichAsync(notification, notification.Payment.InvoiceId, ct);
    }

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
    {
        if (!notification.Payment.PaymentSuccess || notification.Payment.PaymentType != PaymentType.Payment)
        {
            return Task.CompletedTask;
        }

        return EnrichAsync(notification, notification.Payment.InvoiceId, ct);
    }

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken ct) =>
        EnrichAsync(notification, notification.Invoice.Id, ct);

    private async Task EnrichAsync(MerchelloNotification notification, Guid invoiceId, CancellationToken ct)
    {
        if (invoiceId == Guid.Empty)
            return;

        try
        {
            var suggestions = await upsellEngine.GetSuggestionsForInvoiceAsync(invoiceId, ct);

            if (suggestions.Count > 0)
            {
                notification.State["UpsellSuggestions"] = suggestions;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to generate upsell suggestions for email on invoice {InvoiceId}", invoiceId);
            // Non-critical: email sends without upsells
        }
    }
}
