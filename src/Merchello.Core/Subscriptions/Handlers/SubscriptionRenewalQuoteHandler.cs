using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Subscriptions.Handlers;

/// <summary>
/// Keeps what the shopper was shown for renewal delivery on the order line, so that the subscription charges that amount.
/// </summary>
[NotificationHandlerPriority(1500)]
public class SubscriptionRenewalQuoteHandler(
    ISubscriptionRenewalQuoteService renewalQuoteService,
    ILogger<SubscriptionRenewalQuoteHandler> logger)
    : INotificationAsyncHandler<InvoiceSavingNotification>
{
    public async Task HandleAsync(InvoiceSavingNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            await renewalQuoteService.RecordOnInvoiceAsync(notification.Invoice, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The order matters more: without the record, renewals charge nothing for delivery
            logger.LogError(ex, "Could not work out renewal delivery for invoice {InvoiceId}.", notification.Invoice.Id);
        }
    }
}
