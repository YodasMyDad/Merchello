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
/// Closes the payment links of an invoice at their provider when it no longer takes a payment: it is cancelled, paid in
/// full, refunded or charged back. Links of some providers (e.g., Stripe) could otherwise be paid again and again.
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
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<PaymentDisputeResolvedNotification>,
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

            // Changes nothing when the invoice has no link
            await paymentLinkService.DeactivatePaymentLinkAsync(invoiceId, cancellationToken);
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

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken)
        => HandleMoneyReturnedAsync(notification.OriginalPayment, cancellationToken);

    public Task HandleAsync(PaymentDisputeResolvedNotification notification, CancellationToken cancellationToken)
        => HandleMoneyReturnedAsync(notification.Payment, cancellationToken);

    /// <summary>
    /// The state of the order decides, not the refund: after a part refund, or a refund of money that did not belong to the
    /// order, the customer still has to pay.
    /// </summary>
    private async Task HandleMoneyReturnedAsync(Accounting.Models.Payment payment, CancellationToken cancellationToken)
    {
        try
        {
            using var resolvedStoreScope = storeContext.BeginResolvedStoreScope(await ResolveInvoiceStoreAsync(payment, cancellationToken));
            if (await paymentLinkService.GetPaymentLinkForInvoiceAsync(payment.InvoiceId, cancellationToken) is { IsRefunded: true } or { IsChargedBack: true })
            {
                await paymentLinkService.DeactivatePaymentLinkAsync(payment.InvoiceId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to deactivate payment link after money of invoice {InvoiceId} was given back.",
                payment.InvoiceId);
        }
    }

    // Only finds the store: a scope that an async method opens ends when that method returns
    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveInvoiceStoreAsync(
        Accounting.Models.Payment payment,
        CancellationToken cancellationToken)
    {
        var storeId = payment.Invoice?.StoreId;
        if (!storeId.HasValue && invoiceService != null)
        {
            storeId = (await invoiceService.GetInvoiceAsync(payment.InvoiceId, cancellationToken))?.StoreId;
        }

        return await storeContext.ResolveStoreScopeTargetAsync(storeId, multiStoreService, cancellationToken);
    }

    private async Task HandlePaymentSettledAsync(Accounting.Models.Payment? payment, CancellationToken cancellationToken)
    {
        try
        {
            if (payment is not { PaymentSuccess: true, PaymentType: PaymentType.Payment })
            {
                return;
            }

            var invoiceId = payment.InvoiceId;
            using var resolvedStoreScope = storeContext.BeginResolvedStoreScope(await ResolveInvoiceStoreAsync(payment, cancellationToken));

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
