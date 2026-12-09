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
    IPaymentService? paymentService = null)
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
    #region Orders

    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.OrderCreated, notification, notification.Order.Id, "Order", ct);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.OrderStatusChanged, notification, notification.Order.Id, "Order", ct);

    public async Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken ct)
    {
        await ProcessEmailsAsync(Constants.EmailTopics.OrderCustomStatusChanged, notification, notification.Order.Id, "Order", ct);

        var customTopic = notification.NewStatus?.TriggerEmailTopic;
        if (!string.IsNullOrWhiteSpace(customTopic) &&
            !string.Equals(customTopic, Constants.EmailTopics.OrderCustomStatusChanged, StringComparison.OrdinalIgnoreCase))
        {
            await ProcessEmailsAsync(customTopic, notification, notification.Order.Id, "Order", ct);
        }
    }

    #endregion

    #region Invoices

    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.InvoiceCreated, notification, notification.Invoice.Id, "Invoice", ct);

    public Task HandleAsync(InvoiceDeletedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.InvoiceDeleted, notification, notification.Invoice.Id, "Invoice", ct);

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.OrderCancelled, notification, notification.Invoice.Id, "Invoice", ct);

    public Task HandleAsync(InvoiceReminderNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.InvoiceReminder, notification, notification.Invoice.Id, "Invoice", ct);

    public Task HandleAsync(InvoiceOverdueNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.InvoiceOverdue, notification, notification.Invoice.Id, "Invoice", ct);

    #endregion

    #region Payments

    public async Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
    {
        // Only send payment emails for successful payment transactions (never failed charges or refunds)
        if (!notification.Payment.PaymentSuccess || notification.Payment.PaymentType != PaymentType.Payment)
        {
            return;
        }

        await ProcessEmailsAsync(Constants.EmailTopics.PaymentCreated, notification, notification.Payment.InvoiceId, "Payment", ct);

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

        await ProcessEmailsAsync(Constants.EmailTopics.InvoicePaid, notification, notification.Payment.InvoiceId, "Invoice", ct);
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

            await ProcessEmailsAsync(Constants.EmailTopics.InvoicePaid, paymentNotification, notification.Payment.InvoiceId, "Invoice", ct);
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
        => ProcessEmailsAsync(
            Constants.EmailTopics.PaymentFailed,
            notification,
            notification.InvoiceId ?? Guid.Empty,
            "Invoice",
            ct);

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
    {
        // Dispatch to both payment and invoice topics so either configuration works
        await ProcessEmailsAsync(Constants.EmailTopics.PaymentRefunded, notification, notification.RefundPayment.InvoiceId, "Payment", ct);
        await ProcessEmailsAsync(Constants.EmailTopics.InvoiceRefunded, notification, notification.RefundPayment.InvoiceId, "Invoice", ct);
    }

    #endregion

    #region Customers

    public Task HandleAsync(CustomerCreatedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CustomerCreated, notification, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerSavedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CustomerUpdated, notification, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerPasswordResetRequestedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CustomerPasswordReset, notification, notification.Customer.Id, "Customer", ct);

    #endregion

    #region Shipments

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
    {
        await ProcessEmailsAsync(Constants.EmailTopics.ShipmentCreated, notification, notification.Shipment.Id, "Shipment", ct);

        // Only send shipment.preparing when the shipment is actually created in Preparing status
        // (skip when created directly as Shipped via MarkAsShipped = true or a shipped 3PL webhook)
        if (notification.Shipment.Status == ShipmentStatus.Preparing)
        {
            await ProcessEmailsAsync(Constants.EmailTopics.ShipmentPreparing, notification, notification.Shipment.Id, "Shipment", ct);
        }
    }

    public Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.ShipmentUpdated, notification, notification.Shipment.Id, "Shipment", ct);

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
            await ProcessEmailsAsync(topic, notification, notification.Shipment.Id, "Shipment", ct);
        }
    }

    #endregion

    #region Inventory

    public Task HandleAsync(LowStockNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.InventoryLowStock, notification, notification.ProductId, "Product", ct);

    #endregion

    #region Checkout

    public Task HandleAsync(CheckoutAbandonedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CheckoutAbandoned, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutAbandonedFirstNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CheckoutAbandonedFirst, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutAbandonedReminderNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CheckoutAbandonedReminder, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutAbandonedFinalNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CheckoutAbandonedFinal, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutRecoveredNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CheckoutRecovered, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutRecoveryConvertedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.CheckoutConverted, notification, notification.InvoiceId, "Invoice", ct);

    #endregion

    #region Digital Products

    public Task HandleAsync(DigitalProductDeliveredNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.DigitalProductDelivered, notification, notification.Invoice.Id, "Invoice", ct);

    #endregion

    #region Fulfilment

    public Task HandleAsync(SupplierOrderNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.FulfilmentSupplierOrder, notification, notification.OrderId, "Order", ct);

    #endregion

    #region Gift Cards & Draft Orders

    public Task HandleAsync(GiftCardActivatedNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.GiftCardDelivered, notification, notification.GiftCard.Id, "GiftCard", ct);

    public Task HandleAsync(GiftCardExpiringNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.GiftCardExpiring, notification, notification.GiftCard.Id, "GiftCard", ct);

    public Task HandleAsync(DraftOrderLinkSentNotification notification, CancellationToken ct)
        => ProcessEmailsAsync(Constants.EmailTopics.DraftOrderPaymentLink, notification, notification.DraftOrder.Id, "DraftOrder", ct);

    #endregion

    /// <summary>
    /// Processes all email configurations for a given topic and queues deliveries.
    /// </summary>
    private async Task ProcessEmailsAsync<TNotification>(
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
            var queuedCount = notification.State.TryGetValue("EmailsQueued", out var existingObj) && existingObj is int existingCount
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
                        notification.State["EmailsQueued"] = queuedCount;
                        notification.State["LastEmailDeliveryId"] = delivery.Id;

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
