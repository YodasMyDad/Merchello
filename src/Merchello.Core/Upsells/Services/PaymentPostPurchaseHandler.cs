using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Notification handler that initializes post-purchase upsell flows for non-checkout
/// payment flows (webhooks, API-created payments). Runs at priority 1700 — BEFORE
/// FulfilmentOrderSubmissionHandler (1800) so eligible orders are placed OnHold before 3PL submission.
/// </summary>
[NotificationHandlerPriority(1700)]
public class PaymentPostPurchaseHandler(
    IPostPurchaseUpsellService postPurchaseUpsellService,
    IPaymentProviderManager paymentProviderManager,
    IOptions<UpsellSettings> upsellSettings,
    ILogger<PaymentPostPurchaseHandler> logger,
    IInvoiceService? invoiceService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<PaymentCreatedNotification>
{
    public async Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
    {
        try
        {
            if (RepeatedNotifications.IsRunning)
                return;

            if (!upsellSettings.Value.EnablePostPurchase)
                return;

            var payment = notification.Payment;

            if (payment.PaymentType != PaymentType.Payment || !payment.PaymentSuccess)
                return;

            // Avoid re-triggering for post-purchase upsell charges
            if (string.Equals(payment.Description, "Post-purchase upsell", StringComparison.OrdinalIgnoreCase))
                return;

            if (string.IsNullOrWhiteSpace(payment.PaymentProviderAlias))
                return;

            var invoiceStoreId = payment.Invoice?.StoreId;
            if (!invoiceStoreId.HasValue && invoiceService != null && payment.InvoiceId != Guid.Empty)
            {
                var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, ct);
                invoiceStoreId = invoice?.StoreId;
            }

            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoiceStoreId, multiStoreService, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            var provider = await paymentProviderManager.GetProviderAsync(
                payment.PaymentProviderAlias, requireEnabled: false, ct);

            if (provider?.Metadata.SupportsVaultedPayments != true ||
                provider.Setting?.IsVaultingEnabled != true)
            {
                return;
            }

            await postPurchaseUpsellService.InitializePostPurchaseAsync(
                new InitializePostPurchaseParameters
                {
                    InvoiceId = payment.InvoiceId,
                    ProviderAlias = payment.PaymentProviderAlias,
                }, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to initialize post-purchase upsells for invoice {InvoiceId}.", notification.Payment.InvoiceId);
        }
    }
}
