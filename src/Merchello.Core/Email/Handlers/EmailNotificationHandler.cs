using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Email.Handlers;

/// <summary>
/// Notification handler that processes Merchello notifications and queues email deliveries.
/// Runs at priority 2100 (after timeline logging, before webhooks) to ensure data is finalized before email generation.
/// </summary>
[NotificationHandlerPriority(2100)]
public class EmailNotificationHandler(
    IEmailConfigurationService configurationService,
    IEmailService emailService,
#pragma warning disable CS9113 // Retained for binary/DI constructor compatibility
    IOptions<EmailSettings> options,
#pragma warning restore CS9113
    ILogger<EmailNotificationHandler> logger,
    IPaymentService? paymentService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IInvoiceService? invoiceService = null,
    IAbandonedCheckoutService? abandonedCheckoutService = null)
    : INotificationAsyncHandler<OrderCreatedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<OrderCustomStatusChangedNotification>,
      INotificationAsyncHandler<InvoiceSavedNotification>,
      INotificationAsyncHandler<InvoiceDeletedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<InvoiceReminderNotification>,
      INotificationAsyncHandler<InvoiceOverdueNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<PaymentFailedNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<CustomerCreatedNotification>,
      INotificationAsyncHandler<CustomerSavedNotification>,
      INotificationAsyncHandler<CustomerPasswordResetRequestedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentSavedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<LowStockNotification>,
      INotificationAsyncHandler<CheckoutAbandonedNotification>,
      INotificationAsyncHandler<CheckoutAbandonedFirstNotification>,
      INotificationAsyncHandler<CheckoutAbandonedReminderNotification>,
      INotificationAsyncHandler<CheckoutAbandonedFinalNotification>,
      INotificationAsyncHandler<CheckoutRecoveredNotification>,
      INotificationAsyncHandler<CheckoutRecoveryConvertedNotification>,
      INotificationAsyncHandler<DigitalProductDeliveredNotification>,
      INotificationAsyncHandler<SupplierOrderNotification>,
      INotificationAsyncHandler<GiftCardActivatedNotification>,
      INotificationAsyncHandler<GiftCardExpiringNotification>,
      INotificationAsyncHandler<DraftOrderLinkSentNotification>
{
    private const string EmailsQueuedStateKey = "EmailsQueued";
    private const string LastEmailDeliveryIdStateKey = "LastEmailDeliveryId";

    #region Orders

    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.OrderCreated, notification, notification.Order.Id, "Order", token => BeginOrderStoreScopeAsync(notification.Order, token), ct);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.OrderStatusChanged, notification, notification.Order.Id, "Order", token => BeginOrderStoreScopeAsync(notification.Order, token), ct);

    public async Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken ct)
    {
        try
        {
            using var storeScope = await BeginOrderStoreScopeAsync(notification.Order, ct);

            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.OrderCustomStatusChanged, notification, notification.Order.Id, "Order", ct);

            var customTopic = notification.NewStatus?.TriggerEmailTopic;
            if (!string.IsNullOrWhiteSpace(customTopic) &&
                !string.Equals(customTopic, Constants.EmailTopics.OrderCustomStatusChanged, StringComparison.OrdinalIgnoreCase))
            {
                await ProcessEmailsInActiveScopeAsync(customTopic, notification, notification.Order.Id, "Order", ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to process custom status emails for order {OrderId}", notification.Order.Id);
        }
    }

    #endregion

    #region Invoices

    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.InvoiceCreated, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    public Task HandleAsync(InvoiceDeletedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.InvoiceDeleted, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.OrderCancelled, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    public Task HandleAsync(InvoiceReminderNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.InvoiceReminder, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    public Task HandleAsync(InvoiceOverdueNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.InvoiceOverdue, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    #endregion

    #region Payments

    public async Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
    {
        // Only send payment emails for successful payment transactions (never failed charges or refunds)
        if (!notification.Payment.PaymentSuccess || notification.Payment.PaymentType != PaymentType.Payment)
        {
            return;
        }

        try
        {
            using var storeScope = await BeginPaymentStoreScopeAsync(notification.Payment, ct);

            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.PaymentCreated, notification, notification.Payment.InvoiceId, "Payment", ct);

            // Only dispatch invoice.paid when the invoice is actually fully paid (never for partial payments)
            if (paymentService != null)
            {
                try
                {
                    var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(notification.Payment.InvoiceId, ct);
                    if (paymentStatus != InvoicePaymentStatus.Paid)
                    {
                        return;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to verify payment status for invoice {InvoiceId} before sending invoice.paid email",
                        notification.Payment.InvoiceId);
                    return;
                }
            }

            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.InvoicePaid, notification, notification.Payment.InvoiceId, "Invoice", ct);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to handle PaymentCreatedNotification for invoice {InvoiceId}",
                notification.Payment.InvoiceId);
        }
    }

    public async Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
    {
        try
        {
            if (!notification.Payment.PaymentSuccess || notification.Payment.PaymentType != PaymentType.Payment)
            {
                return;
            }

            if (paymentService != null)
            {
                var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(notification.Payment.InvoiceId, ct);
                if (paymentStatus != InvoicePaymentStatus.Paid)
                {
                    return;
                }
            }

            // Reuse PaymentCreatedNotification shape so existing invoice.paid email templates and token resolvers work unchanged,
            // and carry forward notification.State (e.g., UpsellSuggestions enriched at priority 2050).
            var paymentNotification = new PaymentCreatedNotification(notification.Payment);
            foreach (var (key, value) in notification.State)
            {
                paymentNotification.State[key] = value;
            }

            using var storeScope = await BeginPaymentStoreScopeAsync(notification.Payment, ct);
            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.InvoicePaid, paymentNotification, notification.Payment.InvoiceId, "Invoice", ct);

            if (paymentNotification.State.TryGetValue(EmailsQueuedStateKey, out var emailsQueued))
            {
                notification.State[EmailsQueuedStateKey] = emailsQueued;
            }

            if (paymentNotification.State.TryGetValue(LastEmailDeliveryIdStateKey, out var lastEmailDeliveryId))
            {
                notification.State[LastEmailDeliveryIdStateKey] = lastEmailDeliveryId;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to handle PaymentCapturedNotification for invoice {InvoiceId}",
                notification.Payment.InvoiceId);
        }
    }

    public Task HandleAsync(PaymentFailedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(
            Constants.EmailTopics.PaymentFailed,
            notification,
            notification.InvoiceId ?? Guid.Empty,
            "Invoice",
            token => BeginPaymentFailedStoreScopeAsync(notification, token),
            ct);

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
    {
        try
        {
            using var storeScope = await BeginPaymentStoreScopeAsync(notification.RefundPayment, ct);

            // Dispatch to both payment and invoice topics so either configuration works
            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.PaymentRefunded, notification, notification.RefundPayment.InvoiceId, "Payment", ct);
            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.InvoiceRefunded, notification, notification.RefundPayment.InvoiceId, "Invoice", ct);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to handle PaymentRefundedNotification for invoice {InvoiceId}",
                notification.RefundPayment.InvoiceId);
        }
    }

    #endregion

    #region Customers

    public Task HandleAsync(CustomerCreatedNotification notification, CancellationToken ct)
        => ProcessEmailsAmbientAsync(Constants.EmailTopics.CustomerCreated, notification, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerSavedNotification notification, CancellationToken ct)
        => ProcessEmailsAmbientAsync(Constants.EmailTopics.CustomerUpdated, notification, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerPasswordResetRequestedNotification notification, CancellationToken ct)
        => ProcessEmailsAmbientAsync(Constants.EmailTopics.CustomerPasswordReset, notification, notification.Customer.Id, "Customer", ct);

    #endregion

    #region Shipments

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
    {
        try
        {
            using var storeScope = await BeginShipmentStoreScopeAsync(notification.Shipment, ct);

            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.ShipmentCreated, notification, notification.Shipment.Id, "Shipment", ct);

            // Only send shipment.preparing when the shipment is actually created in Preparing status
            // (skip when created directly as Shipped via MarkAsShipped = true or a shipped 3PL webhook)
            if (notification.Shipment.Status == ShipmentStatus.Preparing)
            {
                await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.ShipmentPreparing, notification, notification.Shipment.Id, "Shipment", ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to handle ShipmentCreatedNotification for shipment {ShipmentId}", notification.Shipment.Id);
        }
    }

    public Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.ShipmentUpdated, notification, notification.Shipment.Id, "Shipment", token => BeginShipmentStoreScopeAsync(notification.Shipment, token), ct);

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
    {
        // Route to appropriate topic based on new status
        var topic = notification.NewStatus switch
        {
            ShipmentStatus.Shipped => Constants.EmailTopics.ShipmentShipped,
            ShipmentStatus.Delivered => Constants.EmailTopics.ShipmentDelivered,
            ShipmentStatus.Cancelled => Constants.EmailTopics.ShipmentCancelled,
            _ => null
        };

        if (topic != null)
        {
            await ProcessEmailsScopedAsync(topic, notification, notification.Shipment.Id, "Shipment", token => BeginShipmentStoreScopeAsync(notification.Shipment, token), ct);
        }
    }

    #endregion

    #region Inventory

    public Task HandleAsync(LowStockNotification notification, CancellationToken ct)
        => ProcessEmailsAmbientAsync(Constants.EmailTopics.InventoryLowStock, notification, notification.ProductId, "Product", ct);

    #endregion

    #region Checkout

    public Task HandleAsync(CheckoutAbandonedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutAbandoned, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", token => BeginAbandonedCheckoutStoreScopeAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutAbandonedFirstNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutAbandonedFirst, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", token => BeginAbandonedCheckoutStoreScopeAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutAbandonedReminderNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutAbandonedReminder, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", token => BeginAbandonedCheckoutStoreScopeAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutAbandonedFinalNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutAbandonedFinal, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", token => BeginAbandonedCheckoutStoreScopeAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutRecoveredNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutRecovered, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", token => BeginAbandonedCheckoutStoreScopeAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutRecoveryConvertedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutConverted, notification, notification.InvoiceId, "Invoice", token => BeginCheckoutRecoveryConvertedStoreScopeAsync(notification.InvoiceId, notification.AbandonedCheckoutId, token), ct);

    #endregion

    #region Digital Products

    public Task HandleAsync(DigitalProductDeliveredNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.DigitalProductDelivered, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    #endregion

    #region Fulfilment

    public Task HandleAsync(SupplierOrderNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.FulfilmentSupplierOrder, notification, notification.OrderId, "Order", token => BeginOrderIdStoreScopeAsync(notification.OrderId, token), ct);

    #endregion

    #region Gift Cards & Draft Orders

    public Task HandleAsync(GiftCardActivatedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.GiftCardDelivered, notification, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    public Task HandleAsync(GiftCardExpiringNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.GiftCardExpiring, notification, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    public Task HandleAsync(DraftOrderLinkSentNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.DraftOrderPaymentLink, notification, notification.DraftOrder.Id, "DraftOrder", notification.DraftOrder.StoreId, ct);

    #endregion

    private async Task<IDisposable?> BeginEntityStoreScopeAsync(Guid? entityStoreId, CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (entityStoreId.HasValue && entityStoreId.Value != Guid.Empty)
        {
            if (!storeContext.IsAllStoresScope && storeContext.CurrentStoreId == entityStoreId.Value)
            {
                return null;
            }

            var store = multiStoreService != null
                ? await multiStoreService.GetStoreByIdAsync(entityStoreId.Value, ct)
                : null;
            return storeContext.BeginScope(entityStoreId.Value, store?.StoreKey, store?.IsDefault ?? false);
        }

        if (!storeContext.IsAllStoresScope && storeContext.IsDefaultStore)
        {
            return null;
        }

        var defaultStore = multiStoreService != null
            ? await multiStoreService.GetDefaultStoreAsync(ct)
            : null;
        return storeContext.BeginScope(
            defaultStore?.Id ?? Guid.Empty,
            defaultStore?.StoreKey ?? StoreContext.DefaultStoreKey,
            isDefaultStore: true);
    }

    private Task<IDisposable?> BeginAmbientOrDefaultStoreScopeAsync(CancellationToken ct)
    {
        if (storeContext == null || !storeContext.IsAllStoresScope)
        {
            return Task.FromResult<IDisposable?>(null);
        }

        return BeginEntityStoreScopeAsync(null, ct);
    }

    private async Task<IDisposable?> BeginOrderStoreScopeAsync(Accounting.Models.Order order, CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        var entityStoreId = order.StoreId ?? order.Invoice?.StoreId;
        if ((!entityStoreId.HasValue || entityStoreId.Value == Guid.Empty) &&
            order.Invoice == null &&
            order.InvoiceId != Guid.Empty &&
            invoiceService != null)
        {
            var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
            entityStoreId = invoice?.StoreId;
        }

        return await BeginEntityStoreScopeAsync(entityStoreId, ct);
    }

    private async Task<IDisposable?> BeginOrderIdStoreScopeAsync(Guid orderId, CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (orderId != Guid.Empty && invoiceService != null)
        {
            var order = await invoiceService.GetOrderWithDetailsAsync(orderId, ct);
            if (order != null)
            {
                return await BeginEntityStoreScopeAsync(order.StoreId ?? order.Invoice?.StoreId, ct);
            }
        }

        return await BeginAmbientOrDefaultStoreScopeAsync(ct);
    }

    private async Task<IDisposable?> BeginPaymentStoreScopeAsync(Accounting.Models.Payment payment, CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (payment.Invoice != null)
        {
            return await BeginEntityStoreScopeAsync(payment.Invoice.StoreId, ct);
        }

        if (payment.InvoiceId != Guid.Empty && invoiceService != null)
        {
            var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, ct);
            if (invoice != null)
            {
                return await BeginEntityStoreScopeAsync(invoice.StoreId, ct);
            }
        }

        return await BeginAmbientOrDefaultStoreScopeAsync(ct);
    }

    private async Task<IDisposable?> BeginPaymentFailedStoreScopeAsync(PaymentFailedNotification notification, CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (notification.Invoice != null)
        {
            return await BeginEntityStoreScopeAsync(notification.Invoice.StoreId, ct);
        }

        if (notification.InvoiceId is Guid invoiceId && invoiceId != Guid.Empty && invoiceService != null)
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice != null)
            {
                return await BeginEntityStoreScopeAsync(invoice.StoreId, ct);
            }
        }

        return await BeginAmbientOrDefaultStoreScopeAsync(ct);
    }

    private async Task<IDisposable?> BeginShipmentStoreScopeAsync(Shipment shipment, CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (shipment.Order != null)
        {
            return await BeginOrderStoreScopeAsync(shipment.Order, ct);
        }

        if (shipment.OrderId != Guid.Empty && invoiceService != null)
        {
            var order = await invoiceService.GetOrderWithDetailsAsync(shipment.OrderId, ct);
            if (order != null)
            {
                return await BeginEntityStoreScopeAsync(order.StoreId ?? order.Invoice?.StoreId, ct);
            }
        }

        return await BeginAmbientOrDefaultStoreScopeAsync(ct);
    }

    private async Task<IDisposable?> BeginAbandonedCheckoutStoreScopeAsync(Guid abandonedCheckoutId, CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (abandonedCheckoutId != Guid.Empty && abandonedCheckoutService != null)
        {
            var abandoned = await abandonedCheckoutService.GetByIdAsync(abandonedCheckoutId, ct);
            if (abandoned != null)
            {
                return await BeginEntityStoreScopeAsync(abandoned.StoreId, ct);
            }
        }

        return await BeginAmbientOrDefaultStoreScopeAsync(ct);
    }

    private async Task<IDisposable?> BeginCheckoutRecoveryConvertedStoreScopeAsync(
        Guid invoiceId,
        Guid abandonedCheckoutId,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (invoiceId != Guid.Empty && invoiceService != null)
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice != null)
            {
                return await BeginEntityStoreScopeAsync(invoice.StoreId, ct);
            }
        }

        return await BeginAbandonedCheckoutStoreScopeAsync(abandonedCheckoutId, ct);
    }

    private Task ProcessEmailsForStoreAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid entityId,
        string entityType,
        Guid? entityStoreId,
        CancellationToken ct) where TNotification : MerchelloNotification
        => ProcessEmailsScopedAsync(topic, notification, entityId, entityType, token => BeginEntityStoreScopeAsync(entityStoreId, token), ct);

    private Task ProcessEmailsAmbientAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid entityId,
        string entityType,
        CancellationToken ct) where TNotification : MerchelloNotification
        => ProcessEmailsScopedAsync(topic, notification, entityId, entityType, BeginAmbientOrDefaultStoreScopeAsync, ct);

    private async Task ProcessEmailsScopedAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid entityId,
        string entityType,
        Func<CancellationToken, Task<IDisposable?>> beginStoreScopeAsync,
        CancellationToken ct) where TNotification : MerchelloNotification
    {
        try
        {
            using var storeScope = await beginStoreScopeAsync(ct);
            await ProcessEmailsInActiveScopeAsync(topic, notification, entityId, entityType, ct);
        }
        catch (Exception ex)
        {
            // Never let email failures break the main operation
            logger.LogError(ex, "Failed to process emails for topic {Topic}", topic);
        }
    }

    /// <summary>
    /// Processes all email configurations for a given topic and queues deliveries within the active store scope.
    /// </summary>
    private async Task ProcessEmailsInActiveScopeAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid entityId,
        string entityType,
        CancellationToken ct) where TNotification : MerchelloNotification
    {
        try
        {
            // Get all enabled email configurations for this topic
            var configurations = await configurationService.GetEnabledByTopicAsync(topic, ct);

            if (configurations.Count == 0)
            {
                logger.LogDebug("No email configurations found for topic {Topic}", topic);
                return;
            }

            logger.LogDebug("Found {Count} email configuration(s) for topic {Topic}", configurations.Count, topic);

            // Queue an email delivery for each configuration and attempt bounded inline dispatch
            var queuedCount = notification.State.TryGetValue(EmailsQueuedStateKey, out var existingObj) && existingObj is int existingCount
                ? existingCount
                : 0;

            foreach (var config in configurations)
            {
                try
                {
                    var delivery = await emailService.QueueDeliveryAsync(config, notification, entityId, entityType, ct);
                    if (delivery != null)
                    {
                        queuedCount++;
                        notification.State[EmailsQueuedStateKey] = queuedCount;
                        notification.State[LastEmailDeliveryIdStateKey] = delivery.Id;

                        if (delivery.Status == OutboundDeliveryStatus.Pending)
                        {
                            await emailService.TryDeliverInlineAsync(delivery.Id, ct);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Don't let one failed queue break the others
                    logger.LogError(ex,
                        "Failed to queue email for configuration {ConfigurationId} ({ConfigurationName})",
                        config.Id, config.Name);
                }
            }
        }
        catch (Exception ex)
        {
            // Never let email failures break the main operation
            logger.LogError(ex, "Failed to process emails for topic {Topic}", topic);
        }
    }
}
