using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.DraftOrders.Handlers;

/// <summary>
/// Completes a linked <see cref="Models.DraftOrder"/> (and revokes its payment link token)
/// when payment settles/authorizes in full or a Purchase Order invoice is confirmed for
/// a checkout invoice initiated via <c>/checkout/draft/{token}</c>.
/// </summary>
[NotificationHandlerPriority(1500)]
public class DraftOrderCheckoutCompletionHandler(
    IInvoiceService invoiceService,
    IDraftOrderService draftOrderService,
    ILogger<DraftOrderCheckoutCompletionHandler> logger,
    IPaymentService? paymentService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<InvoiceSavedNotification>
{
    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        TryCompleteDraftOrderAsync(notification.Payment.InvoiceId, notification.Payment.PaymentSuccess, allowPurchaseOrderWithoutPayment: false, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken) =>
        TryCompleteDraftOrderAsync(notification.Payment.InvoiceId, notification.Payment.PaymentSuccess, allowPurchaseOrderWithoutPayment: false, cancellationToken);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken) =>
        TryCompleteDraftOrderAsync(notification.Invoice.Id, paymentSuccess: true, allowPurchaseOrderWithoutPayment: false, cancellationToken);

    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken cancellationToken) =>
        TryCompleteDraftOrderAsync(notification.Invoice.Id, paymentSuccess: true, allowPurchaseOrderWithoutPayment: true, cancellationToken);

    private async Task TryCompleteDraftOrderAsync(
        Guid invoiceId,
        bool paymentSuccess,
        bool allowPurchaseOrderWithoutPayment,
        CancellationToken ct)
    {
        if (!paymentSuccess || invoiceId == Guid.Empty)
        {
            return;
        }

        try
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice == null || invoice.IsCancelled || invoice.IsDeleted)
            {
                return;
            }

            var isConfirmedPurchaseOrder = allowPurchaseOrderWithoutPayment &&
                !string.IsNullOrWhiteSpace(invoice.PurchaseOrder);

            // Complete the draft order when the invoice is fully Paid, fully Authorized (covered by auth + any partial payment),
            // or confirmed as a Purchase Order (SkipPaymentRecording = true where InvoiceSavedNotification is published on confirm).
            if (!isConfirmedPurchaseOrder && paymentService != null)
            {
                var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    StoreCurrencyCode = invoice.StoreCurrencyCode
                });
                var isCovered = status.Status == InvoicePaymentStatus.Paid ||
                                (status.TotalAuthorized > 0m && status.TotalAuthorized >= status.BalanceDue);
                if (!isCovered)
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
                // Resolve and enter the invoice's owning store scope before completing the draft order
                // so DraftOrderService.CompleteFromCheckoutAsync's ApplyStoreScope filter always matches (S07-03).
                var scopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
                using var resolvedStoreScope = storeContext.BeginResolvedStoreScope(scopeTarget);
                await draftOrderService.CompleteFromCheckoutAsync(draftOrderId.Value, invoice.Id, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error marking draft order completed for invoice {InvoiceId}", invoiceId);
        }
    }
}
