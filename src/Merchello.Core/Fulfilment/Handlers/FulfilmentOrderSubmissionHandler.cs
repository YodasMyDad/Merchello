using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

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
    ILogger<FulfilmentOrderSubmissionHandler> logger,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken ct)
        => HandlePaymentSettledAsync(notification.Payment, ct);

    private async Task HandlePaymentSettledAsync(Payment? payment, CancellationToken ct)
    {
        if (payment is not { PaymentSuccess: true, PaymentType: PaymentType.Payment })
        {
            return;
        }

        try
        {
            // Read before the status: a payment that comes in after that has its own mark, which stays
            var work = payment.Invoice is { } paid ? UnfinishedWork.Get(paid.ExtendedData, UnfinishedWork.SubmissionKey) : null;
            if (await TrySubmitOrdersAsync(payment, ct) && work != null && efCoreScopeProvider != null)
            {
                await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, payment.InvoiceId, UnfinishedWork.SubmissionKey, logger, work);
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

    /// <returns>False when something failed, so that an order may not be sent.</returns>
    private async Task<bool> TrySubmitOrdersAsync(Payment payment, CancellationToken ct)
    {
        var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(payment.InvoiceId, ct);
        // A payment can also complete an order of which a part was paid back before.
        var isComplete = paymentStatus == InvoicePaymentStatus.Paid ||
                         (paymentStatus == InvoicePaymentStatus.PartiallyRefunded &&
                          (await paymentService.GetInvoicePaymentStatusDetailsAsync(payment.InvoiceId, ct))?.BalanceDue <= 0m);
        if (!isComplete)
        {
            logger.LogDebug(
                "Skipping fulfilment auto-submission for invoice {InvoiceId}. Current payment status: {Status}.",
                payment.InvoiceId,
                paymentStatus);
            return true;
        }

        var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, ct);
        if (invoice?.Orders == null || invoice.Orders.Count == 0)
        {
            logger.LogDebug(
                "Skipping fulfilment auto-submission for invoice {InvoiceId}. No orders found.",
                payment.InvoiceId);
            return true;
        }

        var isDone = true;
        foreach (var order in invoice.Orders)
        {
            if (order.FulfillmentType == ShipmentType.LocalPickup)
            {
                logger.LogDebug(
                    "Skipping automatic 3PL fulfilment submission for local pickup order {OrderId}.",
                    order.Id);
                continue;
            }

            isDone &= await TrySubmitOrderAsync(order, checksPayment: paymentStatus != InvoicePaymentStatus.Paid, ct);
        }

        return isDone;
    }

    private async Task<bool> TrySubmitOrderAsync(Order order, bool checksPayment, CancellationToken ct)
    {
        try
        {
            var result = await fulfilmentSubmissionService.SubmitOrderAsync(
                new SubmitFulfilmentOrderParameters
                {
                    OrderId = order.Id,
                    Source = FulfilmentSubmissionSource.PaymentCreated,
                    RequirePaidInvoice = checksPayment
                },
                ct);

            if (!result.Success)
            {
                logger.LogWarning(
                    "Fulfilment submission failed for order {OrderId}: {Error}",
                    order.Id,
                    result.Messages.FirstOrDefault()?.Message ?? "Unknown error");
            }

            return true;
        }
        catch (Exception ex)
        {
            // Don't let fulfilment failures break payment processing
            logger.LogError(ex, "Error during automatic fulfilment submission for order {OrderId}. Payment succeeded but fulfilment may need manual intervention.",
                order.Id);
            return false;
        }
    }
}
