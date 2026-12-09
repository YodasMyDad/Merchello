using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.DraftOrders.Handlers;

/// <summary>
/// Completes a linked <see cref="Models.DraftOrder"/> (and revokes its payment link token)
/// when payment settles in full for a checkout invoice initiated via <c>/checkout/draft/{token}</c>.
/// </summary>
[NotificationHandlerPriority(1500)]
public class DraftOrderCheckoutCompletionHandler(
    IInvoiceService invoiceService,
    IDraftOrderService draftOrderService,
    ILogger<DraftOrderCheckoutCompletionHandler> logger,
    IPaymentService? paymentService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        TryCompleteDraftOrderAsync(notification.Payment.InvoiceId, notification.Payment.PaymentSuccess, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken) =>
        TryCompleteDraftOrderAsync(notification.Payment.InvoiceId, notification.Payment.PaymentSuccess, cancellationToken);

    private async Task TryCompleteDraftOrderAsync(Guid invoiceId, bool paymentSuccess, CancellationToken ct)
    {
        if (!paymentSuccess || invoiceId == Guid.Empty)
        {
            return;
        }

        try
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice == null)
            {
                return;
            }

            // Only complete the draft order once the invoice is fully Paid (never on partial split-tender payments)
            if (paymentService != null)
            {
                var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    StoreCurrencyCode = invoice.StoreCurrencyCode
                });
                if (status.Status != InvoicePaymentStatus.Paid)
                {
                    return;
                }
            }

            Guid? draftOrderId = null;
            if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderId, out var rawInvoiceDraft) &&
                Guid.TryParse(rawInvoiceDraft.UnwrapJsonElement()?.ToString(), out var parsedInvoiceDraft))
            {
                draftOrderId = parsedInvoiceDraft;
            }
            else if (invoice.Orders != null)
            {
                foreach (var li in invoice.Orders.SelectMany(o => o.LineItems ?? []))
                {
                    if (li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderId, out var rawLineDraft) &&
                        Guid.TryParse(rawLineDraft.UnwrapJsonElement()?.ToString(), out var parsedLineDraft))
                    {
                        draftOrderId = parsedLineDraft;
                        break;
                    }
                }
            }

            if (draftOrderId.HasValue)
            {
                await draftOrderService.CompleteFromCheckoutAsync(draftOrderId.Value, invoice.Id, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error marking draft order completed for paid invoice {InvoiceId}", invoiceId);
        }
    }
}
