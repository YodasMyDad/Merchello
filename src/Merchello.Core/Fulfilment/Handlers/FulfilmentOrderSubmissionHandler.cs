using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Fulfilment.Handlers;

/// <summary>
/// Handles payment created notifications to automatically submit fully paid invoice orders
/// to fulfilment providers. Runs after business logic handlers but before external sync handlers.
/// </summary>
[NotificationHandlerPriority(1800)]
public class FulfilmentOrderSubmissionHandler(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IFulfilmentSubmissionService fulfilmentSubmissionService,
    ILogger<FulfilmentOrderSubmissionHandler> logger)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    private async Task HandlePaymentSettledAsync(Payment payment, CancellationToken ct)
    {
        if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
        {
            return;
        }

        try
        {
            var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(payment.InvoiceId, ct);
            if (paymentStatus != InvoicePaymentStatus.Paid)
            {
                logger.LogDebug(
                    "Skipping fulfilment auto-submission for invoice {InvoiceId}. Current payment status: {Status}.",
                    payment.InvoiceId,
                    paymentStatus);
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, ct);
            if (invoice?.Orders == null || invoice.Orders.Count == 0)
            {
                logger.LogDebug(
                    "Skipping fulfilment auto-submission for invoice {InvoiceId}. No orders found.",
                    payment.InvoiceId);
                return;
            }

            foreach (var order in invoice.Orders)
            {
                if (order.FulfillmentType == ShipmentType.LocalPickup)
                {
                    logger.LogDebug(
                        "Skipping automatic 3PL fulfilment submission for local pickup order {OrderId}.",
                        order.Id);
                    continue;
                }

                await SubmitOrderAsync(order, ct);
            }
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break payment processing
            logger.LogError(ex,
                "Error checking invoice {InvoiceId} for automatic fulfilment submission after payment {PaymentId}.",
                payment.InvoiceId,
                payment.Id);
        }
    }

    private async Task SubmitOrderAsync(Order order, CancellationToken ct)
    {
        try
        {
            var result = await fulfilmentSubmissionService.SubmitOrderAsync(
                new SubmitFulfilmentOrderParameters
                {
                    OrderId = order.Id,
                    Source = FulfilmentSubmissionSource.PaymentCreated,
                    RequirePaidInvoice = false
                },
                ct);

            if (!result.Success)
            {
                logger.LogWarning(
                    "Fulfilment submission failed for order {OrderId}: {Error}",
                    order.Id,
                    result.Messages.FirstOrDefault()?.Message ?? "Unknown error");
            }
        }
        catch (Exception ex)
        {
            // Don't let fulfilment failures break payment processing
            logger.LogError(ex, "Error during automatic fulfilment submission for order {OrderId}. Payment succeeded but fulfilment may need manual intervention.",
                order.Id);
        }
    }
}
