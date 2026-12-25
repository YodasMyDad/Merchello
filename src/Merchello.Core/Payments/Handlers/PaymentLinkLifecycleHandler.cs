using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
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
    ILogger<PaymentLinkLifecycleHandler> logger,
    IInvoiceService? invoiceService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>
{
    public async Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            var invoiceId = notification.Invoice.Id;
            var scopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                notification.Invoice.StoreId,
                multiStoreService,
                cancellationToken);
            using var resolvedStoreScope = storeContext.BeginResolvedStoreScope(scopeTarget);

            var linkInfo = await paymentLinkService.GetPaymentLinkForInvoiceAsync(invoiceId, cancellationToken);
            if (!string.IsNullOrEmpty(linkInfo?.ProviderLinkId) || linkInfo?.StillLiveLinks.Count > 0)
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

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken)
        => HandlePaymentSettledAsync(notification.Payment, cancellationToken);

    private async Task HandlePaymentSettledAsync(Accounting.Models.Payment? payment, CancellationToken cancellationToken)
    {
        try
        {
            if (payment is not { PaymentSuccess: true, PaymentType: PaymentType.Payment })
            {
                return;
            }

            var invoiceId = payment.InvoiceId;
            var invoiceStoreId = payment.Invoice?.StoreId;
            if (!invoiceStoreId.HasValue && invoiceService != null)
            {
                var loadedInvoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
                invoiceStoreId = loadedInvoice?.StoreId;
            }

            var scopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                invoiceStoreId,
                multiStoreService,
                cancellationToken);
            using var resolvedStoreScope = storeContext.BeginResolvedStoreScope(scopeTarget);

            var detailsTask = paymentService.GetInvoicePaymentStatusDetailsAsync(invoiceId, cancellationToken);
            var details = detailsTask != null ? await detailsTask : null;

            bool shouldDeactivate;
            if (details != null)
            {
                shouldDeactivate = details.Status == InvoicePaymentStatus.Paid ||
                                   PaymentService.WasPaidInFull(details) ||
                                   (details.TotalAuthorized > 0m && details.TotalAuthorized >= details.BalanceDue);
            }
            else
            {
                var status = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, cancellationToken);
                shouldDeactivate = status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Authorized;
            }

            if (!shouldDeactivate)
            {
                return;
            }

            var linkInfo = await paymentLinkService.GetPaymentLinkForInvoiceAsync(invoiceId, cancellationToken);
            if (!string.IsNullOrEmpty(linkInfo?.ProviderLinkId) || linkInfo?.StillLiveLinks.Count > 0)
            {
                await paymentLinkService.DeactivatePaymentLinkAsync(invoiceId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to deactivate payment link after invoice {InvoiceId} was paid.",
                payment?.InvoiceId);
        }
    }
}
