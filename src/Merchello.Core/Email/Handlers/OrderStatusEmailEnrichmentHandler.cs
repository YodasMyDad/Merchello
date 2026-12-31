using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Email.Handlers;

/// <summary>
/// Enriches order, invoice, payment, and shipment notifications at priority 2050 (before EmailNotificationHandler at 2100)
/// with the persistent HMAC-signed <c>OrderStatusUrl</c> so customer emails never link to expiring 24-hour confirmation cookies
/// or broken /account routes.
/// </summary>
[NotificationHandlerPriority(2050)]
public class OrderStatusEmailEnrichmentHandler(
    IOrderStatusLookupService orderStatusLookupService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloStoreSettingsService storeSettingsService,
    IStoreContext storeContext,
    ILogger<OrderStatusEmailEnrichmentHandler> logger,
    IMerchelloMultiStoreService? multiStoreService = null)
    : INotificationAsyncHandler<InvoiceSavedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<InvoiceReminderNotification>,
      INotificationAsyncHandler<InvoiceOverdueNotification>,
      INotificationAsyncHandler<OrderCreatedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<OrderCustomStatusChangedNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<ShipmentSavedNotification>
{
    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Invoice, null, null, cancellationToken);

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Invoice, null, null, cancellationToken);

    public Task HandleAsync(InvoiceReminderNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Invoice, null, null, cancellationToken);

    public Task HandleAsync(InvoiceOverdueNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Invoice, null, null, cancellationToken);

    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Order?.Invoice, notification.Order?.InvoiceId, null, cancellationToken);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Order?.Invoice, notification.Order?.InvoiceId, null, cancellationToken);

    public Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Order?.Invoice, notification.Order?.InvoiceId, null, cancellationToken);

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Payment?.Invoice, notification.Payment?.InvoiceId, null, cancellationToken);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Payment?.Invoice, notification.Payment?.InvoiceId, null, cancellationToken);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Invoice, null, null, cancellationToken);

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(
            notification,
            notification.RefundPayment?.Invoice ?? notification.OriginalPayment?.Invoice,
            notification.RefundPayment?.InvoiceId ?? notification.OriginalPayment?.InvoiceId,
            null,
            cancellationToken);

    public Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Shipment?.Order?.Invoice, notification.Shipment?.Order?.InvoiceId, notification.Shipment?.OrderId, cancellationToken);

    public Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Shipment?.Order?.Invoice, notification.Shipment?.Order?.InvoiceId, notification.Shipment?.OrderId, cancellationToken);

    public Task HandleAsync(ShipmentSavedNotification notification, CancellationToken cancellationToken) =>
        EnrichAsync(notification, notification.Shipment?.Order?.Invoice, notification.Shipment?.Order?.InvoiceId, notification.Shipment?.OrderId, cancellationToken);

    private async Task EnrichAsync(
        MerchelloNotification notification,
        Invoice? invoice,
        Guid? invoiceId,
        Guid? orderId,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolvedInvoice = invoice;
            if (resolvedInvoice == null || string.IsNullOrWhiteSpace(resolvedInvoice.InvoiceNumber))
            {
                resolvedInvoice = await LoadInvoiceForTokenAsync(invoiceId, orderId, cancellationToken);
            }

            if (resolvedInvoice == null)
            {
                return;
            }

            var scopeTarget = await StoreScopeFilterExtensions.ResolveStoreScopeTargetAsync(
                storeContext,
                resolvedInvoice.StoreId,
                multiStoreService,
                cancellationToken);
            using (storeContext.BeginResolvedStoreScope(scopeTarget))
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                var statusUrl = await orderStatusLookupService.BuildOrderStatusUrlAsync(
                    resolvedInvoice,
                    runtime.Merchello.Store.WebsiteUrl,
                    cancellationToken);

                if (!string.IsNullOrWhiteSpace(statusUrl))
                {
                    notification.State[Constants.NotificationStateKeys.OrderStatusUrl] = statusUrl;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to enrich {NotificationType} with persistent OrderStatusUrl.", notification.GetType().Name);
        }
    }

    private async Task<Invoice?> LoadInvoiceForTokenAsync(Guid? invoiceId, Guid? orderId, CancellationToken cancellationToken)
    {
        if (!invoiceId.HasValue && !orderId.HasValue)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(async db =>
        {
            if (invoiceId.HasValue && invoiceId.Value != Guid.Empty)
            {
                return await db.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == invoiceId.Value && !i.IsDeleted, cancellationToken);
            }

            if (orderId.HasValue && orderId.Value != Guid.Empty)
            {
                return await db.Orders
                    .AsNoTracking()
                    .Where(o => o.Id == orderId.Value)
                    .Select(o => o.Invoice)
                    .FirstOrDefaultAsync(i => i != null && !i.IsDeleted, cancellationToken);
            }

            return null;
        });
        scope.Complete();
        return invoice;
    }
}
