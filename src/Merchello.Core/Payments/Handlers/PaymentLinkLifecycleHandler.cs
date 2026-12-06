using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Payments.Handlers;

/// <summary>
/// Deactivates active payment links at external providers when an invoice is cancelled
/// or paid in full, preventing reusable provider links (e.g., Stripe) from accepting duplicate payments.
/// </summary>
[NotificationHandlerPriority(1900)]
public class PaymentLinkLifecycleHandler(
    IPaymentLinkService paymentLinkService,
    IPaymentService paymentService,
    ILogger<PaymentLinkLifecycleHandler> logger)
    : INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>
{
    public async Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var invoiceId = notification.Invoice.Id;
            var linkInfo = await paymentLinkService.GetPaymentLinkForInvoiceAsync(invoiceId, cancellationToken);
            if (!string.IsNullOrEmpty(linkInfo?.ProviderLinkId))
            {
                await paymentLinkService.DeactivatePaymentLinkAsync(invoiceId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to deactivate payment link after invoice {InvoiceId} was cancelled.",
                notification.Invoice.Id);
        }
    }

    public async Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (!notification.Payment.PaymentSuccess || notification.Payment.PaymentType != PaymentType.Payment)
            {
                return;
            }

            var invoiceId = notification.Payment.InvoiceId;
            var status = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, cancellationToken);
            if (status != InvoicePaymentStatus.Paid)
            {
                return;
            }

            var linkInfo = await paymentLinkService.GetPaymentLinkForInvoiceAsync(invoiceId, cancellationToken);
            if (!string.IsNullOrEmpty(linkInfo?.ProviderLinkId))
            {
                await paymentLinkService.DeactivatePaymentLinkAsync(invoiceId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to deactivate payment link after invoice {InvoiceId} was paid.",
                notification.Payment.InvoiceId);
        }
    }
}
