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
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>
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

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    private async Task HandlePaymentSettledAsync(Accounting.Models.Payment payment, CancellationToken cancellationToken)
    {
        try
        {
            if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
            {
                return;
            }

            var invoiceId = payment.InvoiceId;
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
                payment.InvoiceId);
        }
    }
}
