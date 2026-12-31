using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.GiftCards.Models;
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
using Merchello.Core.Notifications.Return;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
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
      INotificationAsyncHandler<InvoicePaidByEditNotification>,
      INotificationAsyncHandler<PaymentFailedNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<CustomerCreatedNotification>,
      INotificationAsyncHandler<CustomerSavedNotification>,
      INotificationAsyncHandler<CustomerPasswordResetRequestedNotification>,
      INotificationAsyncHandler<CustomerMarketingConfirmationRequestedNotification>,
      INotificationAsyncHandler<CustomerAccountActivationRequestedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentSavedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<LowStockNotification>,
      INotificationAsyncHandler<BackInStockNotification>,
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
      INotificationAsyncHandler<DraftOrderLinkSentNotification>,
      INotificationAsyncHandler<ReviewInvitationEmailNotification>,
      INotificationAsyncHandler<ReturnRequestedNotification>,
      INotificationAsyncHandler<ReturnApprovedNotification>,
      INotificationAsyncHandler<ReturnRejectedNotification>,
      INotificationAsyncHandler<ReturnReceivedNotification>,
      INotificationAsyncHandler<ReturnRefundedNotification>,
      INotificationAsyncHandler<ReturnStatusChangedNotification>,
      INotificationAsyncHandler<SubscriptionCreatedNotification>,
      INotificationAsyncHandler<SubscriptionRenewedNotification>,
      INotificationAsyncHandler<SubscriptionPaymentFailedNotification>,
      INotificationAsyncHandler<SubscriptionTrialEndingNotification>,
      INotificationAsyncHandler<SubscriptionPausedNotification>,
      INotificationAsyncHandler<SubscriptionResumedNotification>,
      INotificationAsyncHandler<SubscriptionCancelledNotification>,
      INotificationAsyncHandler<SubscriptionEndedNotification>
{
    private const string EmailsQueuedStateKey = "EmailsQueued";
    private const string LastEmailDeliveryIdStateKey = "LastEmailDeliveryId";

    #region Orders

    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.OrderCreated, notification, notification.Order.Id, "Order", token => ResolveOrderStoreScopeTargetAsync(notification.Order, token), ct);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
    {
        if (notification.SuppressCustomerMessages)
        {
            return Task.CompletedTask;
        }

        return ProcessEmailsScopedAsync(Constants.EmailTopics.OrderStatusChanged, notification, notification.Order.Id, "Order", token => ResolveOrderStoreScopeTargetAsync(notification.Order, token), ct);
    }

    public async Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken ct)
    {
        try
        {
            var storeScopeTarget = await ResolveOrderStoreScopeTargetAsync(notification.Order, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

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
    {
        if (notification.SuppressCustomerMessages)
        {
            return Task.CompletedTask;
        }

        return ProcessEmailsForStoreAsync(Constants.EmailTopics.OrderCancelled, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);
    }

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
            var storeScopeTarget = await ResolvePaymentStoreScopeTargetAsync(notification.Payment, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.PaymentCreated, notification, notification.Payment.Id, "Payment", ct);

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

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => SendInvoicePaidAsync(notification, notification.Payment, ct);

    public Task HandleAsync(InvoicePaidByEditNotification notification, CancellationToken ct)
        => SendInvoicePaidAsync(notification, notification.WasPaidBefore ? null : notification.Payment, ct);

    private async Task SendInvoicePaidAsync(MerchelloNotification notification, Accounting.Models.Payment? payment, CancellationToken ct)
    {
        try
        {
            if (payment is not { PaymentSuccess: true, PaymentType: PaymentType.Payment })
            {
                return;
            }

            var storeScopeTarget = await ResolvePaymentStoreScopeTargetAsync(payment, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            if (paymentService != null)
            {
                var paymentStatus = await paymentService.GetInvoicePaymentStatusAsync(payment.InvoiceId, ct);
                if (paymentStatus != InvoicePaymentStatus.Paid)
                {
                    return;
                }
            }

            // Reuse PaymentCreatedNotification shape so existing invoice.paid email templates and token resolvers work unchanged,
            // and carry forward notification.State (e.g., UpsellSuggestions enriched at priority 2050).
            var paymentNotification = new PaymentCreatedNotification(payment);
            foreach (var (key, value) in notification.State)
            {
                paymentNotification.State[key] = value;
            }

            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.InvoicePaid, paymentNotification, payment.InvoiceId, "Invoice", ct);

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
                "Failed to handle {Notification} for invoice {InvoiceId}",
                notification.GetType().Name,
                payment?.InvoiceId);
        }
    }

    public Task HandleAsync(PaymentFailedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(
            Constants.EmailTopics.PaymentFailed,
            notification,
            notification.InvoiceId ?? Guid.Empty,
            "Invoice",
            token => ResolvePaymentFailedStoreScopeTargetAsync(notification, token),
            ct);

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
    {
        try
        {
            var storeScopeTarget = await ResolvePaymentStoreScopeTargetAsync(notification.RefundPayment, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            // Prevent duplicate refund emails when an RMA return refund triggers both PaymentRefunded and ReturnRefunded
            if (!string.IsNullOrWhiteSpace(notification.RefundPayment.IdempotencyKey) &&
                notification.RefundPayment.IdempotencyKey.StartsWith("return-refund-", StringComparison.OrdinalIgnoreCase))
            {
                var returnRefundedConfigs = await configurationService.GetEnabledByTopicAsync(Constants.EmailTopics.ReturnRefunded, ct);
                if (returnRefundedConfigs.Count > 0)
                {
                    logger.LogDebug(
                        "Skipping generic PaymentRefunded/InvoiceRefunded emails for RMA refund {PaymentId} because an enabled return.refunded email exists.",
                        notification.RefundPayment.Id);
                    return;
                }
            }

            // Dispatch to both payment and invoice topics so either configuration works
            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.PaymentRefunded, notification, notification.RefundPayment.Id, "Payment", ct);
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

    public Task HandleAsync(CustomerMarketingConfirmationRequestedNotification notification, CancellationToken ct)
        => ProcessEmailsAmbientAsync(Constants.EmailTopics.CustomerMarketingConfirmation, notification, notification.Customer.Id, "Customer", ct);

    public async Task HandleAsync(CustomerAccountActivationRequestedNotification notification, CancellationToken ct)
    {
        try
        {
            if (notification.StoreId.HasValue)
            {
                await ProcessEmailsForStoreAsync(
                    Constants.EmailTopics.CustomerAccountActivation,
                    notification,
                    notification.Customer.Id,
                    "Customer",
                    notification.StoreId,
                    ct);
            }
            else
            {
                await ProcessEmailsAmbientAsync(
                    Constants.EmailTopics.CustomerAccountActivation,
                    notification,
                    notification.Customer.Id,
                    "Customer",
                    ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to handle CustomerAccountActivationRequestedNotification for customer {CustomerId}",
                notification.Customer.Id);
        }
    }

    #endregion

    #region Shipments

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
    {
        if (notification.SuppressCustomerMessages)
        {
            return;
        }

        try
        {
            var storeScopeTarget = await ResolveShipmentStoreScopeTargetAsync(notification.Shipment, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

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
        => ProcessEmailsScopedAsync(Constants.EmailTopics.ShipmentUpdated, notification, notification.Shipment.Id, "Shipment", token => ResolveShipmentStoreScopeTargetAsync(notification.Shipment, token), ct);

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
    {
        if (notification.SuppressCustomerMessages)
        {
            return;
        }

        // Route to appropriate topic based on new status
        var topic = notification.NewStatus switch
        {
            ShipmentStatus.Shipped => Constants.EmailTopics.ShipmentShipped,
            ShipmentStatus.Delivered => Constants.EmailTopics.ShipmentDelivered,
            ShipmentStatus.ReadyForPickup => Constants.EmailTopics.ShipmentReadyForPickup,
            ShipmentStatus.PickedUp => Constants.EmailTopics.ShipmentPickedUp,
            ShipmentStatus.Cancelled => Constants.EmailTopics.ShipmentCancelled,
            _ => null
        };

        if (topic != null)
        {
            await ProcessEmailsScopedAsync(topic, notification, notification.Shipment.Id, "Shipment", token => ResolveShipmentStoreScopeTargetAsync(notification.Shipment, token), ct);
        }
    }

    #endregion

    #region Inventory

    public Task HandleAsync(LowStockNotification notification, CancellationToken ct)
        => ProcessEmailsAmbientAsync(Constants.EmailTopics.InventoryLowStock, notification, notification.ProductId, "Product", ct);

    public Task HandleAsync(BackInStockNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(
            Constants.EmailTopics.InventoryBackInStock,
            notification,
            notification.SubscriptionId,
            "BackInStockSubscription",
            notification.StoreId,
            ct);

    #endregion

    #region Checkout

    public Task HandleAsync(CheckoutAbandonedNotification notification, CancellationToken ct)
        => ProcessAbandonedCheckoutEmailsAsync(Constants.EmailTopics.CheckoutAbandoned, notification, notification.AbandonedCheckoutId, notification.CustomerEmail, ct);

    public Task HandleAsync(CheckoutAbandonedFirstNotification notification, CancellationToken ct)
        => ProcessAbandonedCheckoutEmailsAsync(Constants.EmailTopics.CheckoutAbandonedFirst, notification, notification.AbandonedCheckoutId, notification.CustomerEmail, ct);

    public Task HandleAsync(CheckoutAbandonedReminderNotification notification, CancellationToken ct)
        => ProcessAbandonedCheckoutEmailsAsync(Constants.EmailTopics.CheckoutAbandonedReminder, notification, notification.AbandonedCheckoutId, notification.CustomerEmail, ct);

    public Task HandleAsync(CheckoutAbandonedFinalNotification notification, CancellationToken ct)
        => ProcessAbandonedCheckoutEmailsAsync(Constants.EmailTopics.CheckoutAbandonedFinal, notification, notification.AbandonedCheckoutId, notification.CustomerEmail, ct);

    public Task HandleAsync(CheckoutRecoveredNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutRecovered, notification, notification.AbandonedCheckoutId, "AbandonedCheckout", token => ResolveAbandonedCheckoutStoreScopeTargetAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutRecoveryConvertedNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.CheckoutConverted, notification, notification.InvoiceId, "Invoice", token => ResolveCheckoutRecoveryConvertedStoreScopeTargetAsync(notification.InvoiceId, notification.AbandonedCheckoutId, token), ct);

    #endregion

    #region Digital Products

    public Task HandleAsync(DigitalProductDeliveredNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.DigitalProductDelivered, notification, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    #endregion

    #region Fulfilment

    public Task HandleAsync(SupplierOrderNotification notification, CancellationToken ct)
        => ProcessEmailsScopedAsync(Constants.EmailTopics.FulfilmentSupplierOrder, notification, notification.OrderId, "Order", token => ResolveOrderIdStoreScopeTargetAsync(notification.OrderId, token), ct);

    #endregion

    #region Gift Cards & Draft Orders

    public async Task HandleAsync(GiftCardActivatedNotification notification, CancellationToken ct)
    {
        try
        {
            var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(notification.GiftCard.StoreId, multiStoreService, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            // Prevent duplicate customer email when a Return settlement mints a brand-new Store Credit card
            // (ReturnRefundedNotification immediately sends return.refunded containing the Store Credit code).
            var isReturnIssuedStoreCredit =
                notification.GiftCard.CardType == GiftCardType.StoreCredit &&
                (notification.GiftCard.ExtendedData.ContainsKey("_TransientReturnId") ||
                 (notification.GiftCard.Transactions?.Any(t => t.ReturnId.HasValue) ?? false));

            if (isReturnIssuedStoreCredit)
            {
                var returnRefundedConfigs = await configurationService.GetEnabledByTopicAsync(Constants.EmailTopics.ReturnRefunded, ct);
                if (returnRefundedConfigs.Count > 0)
                {
                    logger.LogDebug(
                        "Skipping generic gift_card.delivered email for return-issued store credit {GiftCardId} because an enabled return.refunded email exists.",
                        notification.GiftCard.Id);
                    return;
                }
            }

            await ProcessEmailsInActiveScopeAsync(Constants.EmailTopics.GiftCardDelivered, notification, notification.GiftCard.Id, "GiftCard", ct);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to handle GiftCardActivatedNotification for gift card {GiftCardId}",
                notification.GiftCard.Id);
        }
    }

    public Task HandleAsync(GiftCardExpiringNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.GiftCardExpiring, notification, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    public Task HandleAsync(DraftOrderLinkSentNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.DraftOrderPaymentLink, notification, notification.DraftOrder.Id, "DraftOrder", notification.DraftOrder.StoreId, ct);

    public Task HandleAsync(ReviewInvitationEmailNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(
            notification.IsReminder ? Constants.EmailTopics.ReviewReminder : Constants.EmailTopics.ReviewRequest,
            notification,
            notification.Invitation.Id,
            "ReviewInvitation",
            notification.StoreId,
            ct);

    #endregion

    #region Returns

    public Task HandleAsync(ReturnRequestedNotification notification, CancellationToken ct)
    {
        // When a return is auto-approved during creation, skip sending a separate "Return Requested" email
        // because "Return Approved" is immediately queued for the same RMA.
        if (notification.IsAutoApproved)
        {
            return Task.CompletedTask;
        }

        return ProcessEmailsForStoreAsync(
            Constants.EmailTopics.ReturnRequested,
            notification,
            notification.Return.Id,
            "Return",
            notification.Return.StoreId ?? notification.Return.Invoice?.StoreId,
            ct);
    }

    public Task HandleAsync(ReturnApprovedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.ReturnApproved, notification, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnRejectedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.ReturnRejected, notification, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnReceivedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.ReturnReceived, notification, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnRefundedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.ReturnRefunded, notification, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnStatusChangedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.ReturnStatusChanged, notification, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    #endregion

    #region Subscriptions

    public Task HandleAsync(SubscriptionCreatedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionCreated, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionRenewedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionRenewed, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId ?? notification.RenewalInvoice?.StoreId, ct);

    public Task HandleAsync(SubscriptionPaymentFailedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionPaymentFailed, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionTrialEndingNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionTrialEnding, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionPausedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionPaused, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionResumedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionResumed, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionCancelledNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionCancelled, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionEndedNotification notification, CancellationToken ct)
        => ProcessEmailsForStoreAsync(Constants.EmailTopics.SubscriptionEnded, notification, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    #endregion

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveEntityStoreScopeTargetAsync(
        Guid? entityStoreId,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (entityStoreId.HasValue && entityStoreId.Value != Guid.Empty)
        {
            var store = multiStoreService != null
                ? await multiStoreService.GetStoreByIdAsync(entityStoreId.Value, ct)
                : null;
            return (entityStoreId.Value, store?.StoreKey ?? storeContext.CurrentStoreKey, store?.IsDefault ?? false);
        }

        var defaultStore = multiStoreService != null
            ? await multiStoreService.GetDefaultStoreAsync(ct)
            : null;
        return (
            defaultStore?.Id ?? Guid.Empty,
            defaultStore?.StoreKey ?? StoreContext.DefaultStoreKey,
            true);
    }

    private Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveAmbientOrDefaultStoreScopeTargetAsync(CancellationToken ct)
    {
        if (storeContext == null)
        {
            return Task.FromResult<(Guid StoreId, string? StoreKey, bool IsDefault)?>(null);
        }

        if (storeContext.IsAllStoresScope || storeContext.CurrentStoreId == Guid.Empty)
        {
            return ResolveEntityStoreScopeTargetAsync(null, ct);
        }

        return Task.FromResult<(Guid StoreId, string? StoreKey, bool IsDefault)?>(
            (storeContext.CurrentStoreId, storeContext.CurrentStoreKey, storeContext.IsDefaultStore));
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveOrderStoreScopeTargetAsync(
        Accounting.Models.Order order,
        CancellationToken ct)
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

        return await ResolveEntityStoreScopeTargetAsync(entityStoreId, ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveOrderIdStoreScopeTargetAsync(
        Guid orderId,
        CancellationToken ct)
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
                return await ResolveEntityStoreScopeTargetAsync(order.StoreId ?? order.Invoice?.StoreId, ct);
            }
        }

        return await ResolveAmbientOrDefaultStoreScopeTargetAsync(ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolvePaymentStoreScopeTargetAsync(
        Accounting.Models.Payment payment,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (payment.Invoice != null)
        {
            return await ResolveEntityStoreScopeTargetAsync(payment.Invoice.StoreId, ct);
        }

        if (payment.InvoiceId != Guid.Empty && invoiceService != null)
        {
            var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, ct);
            if (invoice != null)
            {
                return await ResolveEntityStoreScopeTargetAsync(invoice.StoreId, ct);
            }
        }

        return await ResolveAmbientOrDefaultStoreScopeTargetAsync(ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolvePaymentFailedStoreScopeTargetAsync(
        PaymentFailedNotification notification,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (notification.Invoice != null)
        {
            return await ResolveEntityStoreScopeTargetAsync(notification.Invoice.StoreId, ct);
        }

        if (notification.InvoiceId is Guid invoiceId && invoiceId != Guid.Empty && invoiceService != null)
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice != null)
            {
                return await ResolveEntityStoreScopeTargetAsync(invoice.StoreId, ct);
            }
        }

        return await ResolveAmbientOrDefaultStoreScopeTargetAsync(ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveShipmentStoreScopeTargetAsync(
        Shipment shipment,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (shipment.Order != null)
        {
            return await ResolveOrderStoreScopeTargetAsync(shipment.Order, ct);
        }

        if (shipment.OrderId != Guid.Empty && invoiceService != null)
        {
            var order = await invoiceService.GetOrderWithDetailsAsync(shipment.OrderId, ct);
            if (order != null)
            {
                return await ResolveEntityStoreScopeTargetAsync(order.StoreId ?? order.Invoice?.StoreId, ct);
            }
        }

        return await ResolveAmbientOrDefaultStoreScopeTargetAsync(ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveAbandonedCheckoutStoreScopeTargetAsync(
        Guid abandonedCheckoutId,
        CancellationToken ct)
    {
        if (storeContext == null)
        {
            return null;
        }

        if (abandonedCheckoutId != Guid.Empty && abandonedCheckoutService != null)
        {
            var storeIdTask = abandonedCheckoutService.TryGetStoreIdAsync(abandonedCheckoutId, ct);
            if (storeIdTask != null)
            {
                var (found, storeId) = await storeIdTask;
                if (found)
                {
                    return await ResolveEntityStoreScopeTargetAsync(storeId, ct);
                }
            }

            var abandoned = await abandonedCheckoutService.GetByIdAsync(abandonedCheckoutId, ct);
            if (abandoned != null)
            {
                return await ResolveEntityStoreScopeTargetAsync(abandoned.StoreId, ct);
            }
        }

        return await ResolveAmbientOrDefaultStoreScopeTargetAsync(ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveCheckoutRecoveryConvertedStoreScopeTargetAsync(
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
                return await ResolveEntityStoreScopeTargetAsync(invoice.StoreId, ct);
            }
        }

        return await ResolveAbandonedCheckoutStoreScopeTargetAsync(abandonedCheckoutId, ct);
    }

    private Task ProcessEmailsForStoreAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid entityId,
        string entityType,
        Guid? entityStoreId,
        CancellationToken ct) where TNotification : MerchelloNotification
        => ProcessEmailsScopedAsync(topic, notification, entityId, entityType, token => ResolveEntityStoreScopeTargetAsync(entityStoreId, token), ct);

    private Task ProcessEmailsAmbientAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid entityId,
        string entityType,
        CancellationToken ct) where TNotification : MerchelloNotification
        => ProcessEmailsScopedAsync(topic, notification, entityId, entityType, ResolveAmbientOrDefaultStoreScopeTargetAsync, ct);

    private async Task ProcessAbandonedCheckoutEmailsAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid abandonedCheckoutId,
        string? customerEmail,
        CancellationToken ct) where TNotification : MerchelloNotification
    {
        try
        {
            var storeScopeTarget = await ResolveAbandonedCheckoutStoreScopeTargetAsync(abandonedCheckoutId, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            if (abandonedCheckoutService != null)
            {
                var suppressionReason = await abandonedCheckoutService.GetEmailSuppressionReasonAsync(
                    abandonedCheckoutId,
                    customerEmail,
                    ct);
                if (!string.IsNullOrWhiteSpace(suppressionReason))
                {
                    logger.LogInformation(
                        "Suppressed email for topic {Topic} on abandoned checkout {AbandonedCheckoutId}: {Reason}",
                        topic,
                        abandonedCheckoutId,
                        suppressionReason);
                    return;
                }
            }

            await ProcessEmailsInActiveScopeAsync(topic, notification, abandonedCheckoutId, "AbandonedCheckout", ct);
        }
        catch (Exception ex)
        {
            // Never let email failures break the main operation
            logger.LogError(ex, "Failed to process emails for topic {Topic}", topic);
        }
    }

    private async Task ProcessEmailsScopedAsync<TNotification>(
        string topic,
        TNotification notification,
        Guid entityId,
        string entityType,
        Func<CancellationToken, Task<(Guid StoreId, string? StoreKey, bool IsDefault)?>> resolveStoreScopeTargetAsync,
        CancellationToken ct) where TNotification : MerchelloNotification
    {
        try
        {
            var storeScopeTarget = await resolveStoreScopeTargetAsync(ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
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
                if (RepeatedNotifications.IsStored(OutboundDeliveryType.Email, config.Id, topic, entityId))
                {
                    continue;
                }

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
