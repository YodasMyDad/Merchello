using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Checkout.Handlers;

/// <summary>
/// Completes abandoned-checkout tracking once an order is confirmed/paid:
/// deletes never-abandoned Active records, converts genuinely abandoned/recovered records,
/// and suppresses cross-basket open checkouts for the same customer.
/// Handles both payment notifications and confirmed non-payment checkout orders (e.g., Purchase Orders / $0 orders).
/// </summary>
[NotificationHandlerPriority(1500)]
public class AbandonedCheckoutConversionHandler(
    IAbandonedCheckoutService abandonedCheckoutService,
    IInvoiceService invoiceService,
    ILogger<AbandonedCheckoutConversionHandler> logger)
    : INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoiceSavedNotification>
{
    private const string NotificationsPublishedKey = "NotificationsPublished";

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => HandlePaymentAsync(notification.Payment, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => HandlePaymentAsync(notification.Payment, ct);

    public async Task HandleAsync(InvoiceSavedNotification notification, CancellationToken ct)
    {
        var invoice = notification.Invoice;
        try
        {
            if (invoice.IsCancelled || invoice.IsDeleted)
            {
                return;
            }

            // Only complete tracking for confirmed checkout orders (Purchase Orders, $0 orders,
            // or orders whose deferred post-confirmation notifications have been published).
            // Pre-payment unpaid invoices created before payment confirmation must keep tracking active.
            var isConfirmedOrder = !string.IsNullOrWhiteSpace(invoice.PurchaseOrder) ||
                                   invoice.Total <= 0m ||
                                   invoice.ExtendedData.ContainsKey(NotificationsPublishedKey);

            if (!isConfirmedOrder)
            {
                return;
            }

            await abandonedCheckoutService.CompleteCheckoutForBasketAsync(
                invoice.BasketId,
                invoice.Id,
                invoice.CustomerId,
                invoice.BillingAddress?.Email,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to complete abandoned checkout tracking for saved invoice {InvoiceId}.", invoice.Id);
        }
    }

    private async Task HandlePaymentAsync(Payment payment, CancellationToken ct)
    {
        try
        {
            if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
            {
                return;
            }

            var invoice = payment.Invoice ?? await invoiceService.GetInvoiceAsync(payment.InvoiceId, ct);
            if (invoice == null)
            {
                return;
            }

            await abandonedCheckoutService.CompleteCheckoutForBasketAsync(
                invoice.BasketId,
                invoice.Id,
                invoice.CustomerId,
                invoice.BillingAddress?.Email,
                ct);

            logger.LogDebug(
                "Completed abandoned checkout tracking after successful payment for invoice {InvoiceId}.",
                invoice.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to complete abandoned checkout tracking for invoice {InvoiceId}.", payment.InvoiceId);
        }
    }
}
