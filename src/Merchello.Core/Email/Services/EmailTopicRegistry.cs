using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Fulfilment.Notifications;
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

namespace Merchello.Core.Email.Services;

/// <summary>
/// Registry of email topics that map to internal notifications.
/// These are the topics that can trigger automated emails.
/// </summary>
public class EmailTopicRegistry : IEmailTopicRegistry
{
    private readonly Dictionary<string, EmailTopic> _topics;

    public EmailTopicRegistry()
    {
        _topics = new Dictionary<string, EmailTopic>
        {
            // Orders
            [Constants.EmailTopics.OrderCreated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.OrderCreated,
                DisplayName = "Order Created (Per Warehouse)",
                Description = "Triggered per warehouse fulfilment order (fires multiple times on split-warehouse checkouts). Use for warehouse or fulfilment alerts; use Invoice Created for customer order confirmations.",
                Category = "Orders",
                NotificationType = typeof(OrderCreatedNotification)
            },
            [Constants.EmailTopics.OrderStatusChanged] = new EmailTopic
            {
                Topic = Constants.EmailTopics.OrderStatusChanged,
                DisplayName = "Order Status Changed",
                Description = "Triggered when an order's status changes. Use for status update emails.",
                Category = "Orders",
                NotificationType = typeof(OrderStatusChangedNotification)
            },
            [Constants.EmailTopics.OrderCustomStatusChanged] = new EmailTopic
            {
                Topic = Constants.EmailTopics.OrderCustomStatusChanged,
                DisplayName = "Order Custom Status Changed",
                Description = "Triggered when a merchant-defined custom sub-status is assigned to or changed on an order.",
                Category = "Orders",
                NotificationType = typeof(OrderCustomStatusChangedNotification)
            },
            [Constants.EmailTopics.OrderCancelled] = new EmailTopic
            {
                Topic = Constants.EmailTopics.OrderCancelled,
                DisplayName = "Order Cancelled",
                Description = "Triggered when an invoice is cancelled. Use for cancellation notice emails.",
                Category = "Orders",
                NotificationType = typeof(InvoiceCancelledNotification)
            },

            // Invoices
            [Constants.EmailTopics.InvoiceCreated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InvoiceCreated,
                DisplayName = "Order / Invoice Confirmed",
                Description = "Triggered once per checkout when an invoice is created. Recommended for customer order confirmation emails.",
                Category = "Invoices",
                NotificationType = typeof(InvoiceSavedNotification)
            },
            [Constants.EmailTopics.InvoicePaid] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InvoicePaid,
                DisplayName = "Invoice Paid",
                Description = "Triggered when an invoice is paid. Use for payment confirmation emails.",
                Category = "Invoices",
                NotificationType = typeof(PaymentCreatedNotification)
            },
            [Constants.EmailTopics.InvoiceRefunded] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InvoiceRefunded,
                DisplayName = "Invoice Refunded",
                Description = "Triggered when a refund is processed. Use for refund notification emails.",
                Category = "Invoices",
                NotificationType = typeof(PaymentRefundedNotification)
            },
            [Constants.EmailTopics.InvoiceDeleted] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InvoiceDeleted,
                DisplayName = "Invoice Deleted",
                Description = "Triggered when an invoice is deleted. Use for admin notification emails.",
                Category = "Invoices",
                NotificationType = typeof(InvoiceDeletedNotification)
            },
            [Constants.EmailTopics.InvoiceReminder] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InvoiceReminder,
                DisplayName = "Payment Due Reminder",
                Description = "Triggered when an invoice payment is due soon. Use for payment reminder emails.",
                Category = "Invoices",
                NotificationType = typeof(InvoiceReminderNotification)
            },
            [Constants.EmailTopics.InvoiceOverdue] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InvoiceOverdue,
                DisplayName = "Payment Overdue",
                Description = "Triggered when an invoice payment is past due. Use for overdue reminder emails.",
                Category = "Invoices",
                NotificationType = typeof(InvoiceOverdueNotification)
            },

            // Payments
            [Constants.EmailTopics.PaymentCreated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.PaymentCreated,
                DisplayName = "Payment Received",
                Description = "Triggered when a payment is received. Use for payment receipt emails.",
                Category = "Payments",
                NotificationType = typeof(PaymentCreatedNotification)
            },
            [Constants.EmailTopics.PaymentFailed] = new EmailTopic
            {
                Topic = Constants.EmailTopics.PaymentFailed,
                DisplayName = "Payment Failed",
                Description = "Triggered when a payment attempt fails or is declined asynchronously by a payment provider. Use for customer retry notices or admin alerts.",
                Category = "Payments",
                NotificationType = typeof(PaymentFailedNotification)
            },
            [Constants.EmailTopics.PaymentRefunded] = new EmailTopic
            {
                Topic = Constants.EmailTopics.PaymentRefunded,
                DisplayName = "Payment Refunded",
                Description = "Triggered when a refund is processed. Use for refund confirmation emails.",
                Category = "Payments",
                NotificationType = typeof(PaymentRefundedNotification)
            },

            // Shipping
            [Constants.EmailTopics.ShipmentCreated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentCreated,
                DisplayName = "Shipment Created",
                Description = "Triggered when a shipment is created. Use for shipping confirmation emails.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentCreatedNotification)
            },
            [Constants.EmailTopics.ShipmentUpdated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentUpdated,
                DisplayName = "Shipment Updated",
                Description = "Triggered when a shipment is updated. Use for tracking update emails.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentSavedNotification)
            },
            [Constants.EmailTopics.ShipmentPreparing] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentPreparing,
                DisplayName = "Shipment Preparing",
                Description = "Triggered when a shipment is created and being prepared. Use for 'preparing your order' emails.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentCreatedNotification)
            },
            [Constants.EmailTopics.ShipmentShipped] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentShipped,
                DisplayName = "Shipment Shipped",
                Description = "Triggered when a shipment is marked as shipped. Use for shipping notification emails with tracking info.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentStatusChangedNotification)
            },
            [Constants.EmailTopics.ShipmentDelivered] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentDelivered,
                DisplayName = "Shipment Delivered",
                Description = "Triggered when a shipment is marked as delivered. Use for delivery confirmation emails.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentStatusChangedNotification)
            },
            [Constants.EmailTopics.ShipmentReadyForPickup] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentReadyForPickup,
                DisplayName = "Ready for Pickup",
                Description = "Triggered when a Click & Collect local pickup order is marked ready for customer collection.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentStatusChangedNotification)
            },
            [Constants.EmailTopics.ShipmentPickedUp] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentPickedUp,
                DisplayName = "Order Picked Up",
                Description = "Triggered when staff confirm a Click & Collect local pickup order has been collected by the customer.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentStatusChangedNotification)
            },
            [Constants.EmailTopics.ShipmentCancelled] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ShipmentCancelled,
                DisplayName = "Shipment Cancelled",
                Description = "Triggered when a shipment is cancelled. Use for cancellation notification emails.",
                Category = "Shipping",
                NotificationType = typeof(ShipmentStatusChangedNotification)
            },

            // Customers
            [Constants.EmailTopics.CustomerCreated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CustomerCreated,
                DisplayName = "Customer Created",
                Description = "Triggered when a new customer account is created. Use for welcome emails.",
                Category = "Customers",
                NotificationType = typeof(CustomerCreatedNotification)
            },
            [Constants.EmailTopics.CustomerUpdated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CustomerUpdated,
                DisplayName = "Customer Updated",
                Description = "Triggered when a customer's account is updated. Use for account update confirmation.",
                Category = "Customers",
                NotificationType = typeof(CustomerSavedNotification)
            },
            [Constants.EmailTopics.CustomerPasswordReset] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CustomerPasswordReset,
                DisplayName = "Password Reset Requested",
                Description = "Triggered when a customer requests a password reset. Use for password reset emails.",
                Category = "Customers",
                NotificationType = typeof(CustomerPasswordResetRequestedNotification)
            },
            [Constants.EmailTopics.CustomerMarketingConfirmation] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CustomerMarketingConfirmation,
                DisplayName = "Marketing Opt-In Confirmation",
                Description = "Triggered when double opt-in is enabled and a customer opts in to marketing communications. Contains a signed confirmation link.",
                Category = "Customers",
                NotificationType = typeof(CustomerMarketingConfirmationRequestedNotification)
            },
            [Constants.EmailTopics.CustomerAccountActivation] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CustomerAccountActivation,
                DisplayName = "Account Activation Invite",
                Description = "Triggered when a merchant invites a migrated or unlinked customer to set a password and activate their account. Contains a signed single-use activation link.",
                Category = "Customers",
                NotificationType = typeof(CustomerAccountActivationRequestedNotification)
            },

            // Inventory (typically admin-only emails)
            [Constants.EmailTopics.InventoryLowStock] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InventoryLowStock,
                DisplayName = "Low Stock Alert",
                Description = "Triggered when product stock falls below threshold. Use for admin alerts.",
                Category = "Inventory",
                NotificationType = typeof(LowStockNotification)
            },
            [Constants.EmailTopics.InventoryBackInStock] = new EmailTopic
            {
                Topic = Constants.EmailTopics.InventoryBackInStock,
                DisplayName = "Back in Stock Alert",
                Description = "Sent to waitlisted shoppers when an out-of-stock product returns to stock.",
                Category = "Inventory",
                NotificationType = typeof(BackInStockNotification)
            },

            // Checkout - Legacy (generic abandoned notification)
            [Constants.EmailTopics.CheckoutAbandoned] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CheckoutAbandoned,
                DisplayName = "Checkout Abandoned (Generic)",
                Description = "Generic abandoned checkout notification. For 3-email sequences, use the specific first/reminder/final topics instead.",
                Category = "Checkout",
                NotificationType = typeof(CheckoutAbandonedNotification)
            },

            // Checkout - 3-email recovery sequence
            [Constants.EmailTopics.CheckoutAbandonedFirst] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CheckoutAbandonedFirst,
                DisplayName = "Cart Recovery - First Email",
                Description = "First email in the abandoned cart recovery sequence. Sent shortly after abandonment is detected.",
                Category = "Checkout",
                NotificationType = typeof(CheckoutAbandonedFirstNotification)
            },
            [Constants.EmailTopics.CheckoutAbandonedReminder] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CheckoutAbandonedReminder,
                DisplayName = "Cart Recovery - Reminder",
                Description = "Second email in the abandoned cart recovery sequence. Sent 24 hours after the first email (configurable).",
                Category = "Checkout",
                NotificationType = typeof(CheckoutAbandonedReminderNotification)
            },
            [Constants.EmailTopics.CheckoutAbandonedFinal] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CheckoutAbandonedFinal,
                DisplayName = "Cart Recovery - Final Notice",
                Description = "Final email in the abandoned cart recovery sequence. Sent 48 hours after the reminder (configurable).",
                Category = "Checkout",
                NotificationType = typeof(CheckoutAbandonedFinalNotification)
            },

            // Checkout - Recovery outcomes
            [Constants.EmailTopics.CheckoutRecovered] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CheckoutRecovered,
                DisplayName = "Checkout Recovered",
                Description = "Triggered when a customer returns via recovery link. Use for internal analytics.",
                Category = "Checkout",
                NotificationType = typeof(CheckoutRecoveredNotification)
            },
            [Constants.EmailTopics.CheckoutConverted] = new EmailTopic
            {
                Topic = Constants.EmailTopics.CheckoutConverted,
                DisplayName = "Recovery Converted",
                Description = "Triggered when a recovered checkout is converted to an order. Use for success tracking.",
                Category = "Checkout",
                NotificationType = typeof(CheckoutRecoveryConvertedNotification)
            },

            // Digital Products
            [Constants.EmailTopics.DigitalProductDelivered] = new EmailTopic
            {
                Topic = Constants.EmailTopics.DigitalProductDelivered,
                DisplayName = "Digital Product Delivered",
                Description = "Triggered when download links are ready for digital products. Use for delivery emails with download links.",
                Category = "Digital Products",
                NotificationType = typeof(DigitalProductDeliveredNotification)
            },

            // Fulfilment
            [Constants.EmailTopics.FulfilmentSupplierOrder] = new EmailTopic
            {
                Topic = Constants.EmailTopics.FulfilmentSupplierOrder,
                DisplayName = "Supplier Order",
                Description = "Triggered when an order is ready to be sent to a supplier. Use for supplier notification emails with order details.",
                Category = "Fulfilment",
                NotificationType = typeof(SupplierOrderNotification)
            },

            // Gift Cards
            [Constants.EmailTopics.GiftCardDelivered] = new EmailTopic
            {
                Topic = Constants.EmailTopics.GiftCardDelivered,
                DisplayName = "Gift Card Delivered",
                Description = "Triggered when a digital gift card is activated and ready to deliver to the recipient.",
                Category = "Gift Cards",
                NotificationType = typeof(GiftCardActivatedNotification)
            },
            [Constants.EmailTopics.GiftCardExpiring] = new EmailTopic
            {
                Topic = Constants.EmailTopics.GiftCardExpiring,
                DisplayName = "Gift Card Expiring Soon",
                Description = "Triggered before a gift card with remaining balance expires.",
                Category = "Gift Cards",
                NotificationType = typeof(GiftCardExpiringNotification)
            },

            // Draft Orders
            [Constants.EmailTopics.DraftOrderPaymentLink] = new EmailTopic
            {
                Topic = Constants.EmailTopics.DraftOrderPaymentLink,
                DisplayName = "Draft Order Payment Link / Quote",
                Description = "Triggered when a hosted payment link is generated and sent to a customer for a draft order.",
                Category = "Orders",
                NotificationType = typeof(DraftOrderLinkSentNotification)
            },

            // Reviews
            [Constants.EmailTopics.ReviewRequest] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReviewRequest,
                DisplayName = "Product Review Request",
                Description = "Triggered after an order is fulfilled/delivered to invite the buyer to submit a verified product review.",
                Category = "Reviews",
                NotificationType = typeof(ReviewInvitationEmailNotification)
            },
            [Constants.EmailTopics.ReviewReminder] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReviewReminder,
                DisplayName = "Product Review Reminder",
                Description = "Single follow-up reminder sent if the customer has not yet reviewed their recent order.",
                Category = "Reviews",
                NotificationType = typeof(ReviewInvitationEmailNotification)
            },

            // Returns (RMA)
            [Constants.EmailTopics.ReturnRequested] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReturnRequested,
                DisplayName = "Return Requested",
                Description = "Triggered when a customer or staff member submits a new Return Merchandise Authorization (RMA).",
                Category = "Returns",
                NotificationType = typeof(ReturnRequestedNotification)
            },
            [Constants.EmailTopics.ReturnApproved] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReturnApproved,
                DisplayName = "Return Approved",
                Description = "Triggered when a return request is approved with RMA shipping instructions.",
                Category = "Returns",
                NotificationType = typeof(ReturnApprovedNotification)
            },
            [Constants.EmailTopics.ReturnRejected] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReturnRejected,
                DisplayName = "Return Rejected",
                Description = "Triggered when a return request is declined with a rejection reason.",
                Category = "Returns",
                NotificationType = typeof(ReturnRejectedNotification)
            },
            [Constants.EmailTopics.ReturnReceived] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReturnReceived,
                DisplayName = "Return Received",
                Description = "Triggered when returned merchandise is received and inspected at the warehouse.",
                Category = "Returns",
                NotificationType = typeof(ReturnReceivedNotification)
            },
            [Constants.EmailTopics.ReturnRefunded] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReturnRefunded,
                DisplayName = "Return Settled / Refunded",
                Description = "Triggered when a return refund, store credit, or exchange settlement is completed.",
                Category = "Returns",
                NotificationType = typeof(ReturnRefundedNotification)
            },
            [Constants.EmailTopics.ReturnStatusChanged] = new EmailTopic
            {
                Topic = Constants.EmailTopics.ReturnStatusChanged,
                DisplayName = "Return Status Changed",
                Description = "Triggered whenever a return transitions between RMA lifecycle states.",
                Category = "Returns",
                NotificationType = typeof(ReturnStatusChangedNotification)
            },

            // Subscriptions
            [Constants.EmailTopics.SubscriptionCreated] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionCreated,
                DisplayName = "Subscription Created",
                Description = "Triggered when a customer starts a recurring subscription.",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionCreatedNotification)
            },
            [Constants.EmailTopics.SubscriptionRenewed] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionRenewed,
                DisplayName = "Subscription Renewed",
                Description = "Triggered when a recurring subscription billing cycle renews and generates an invoice.",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionRenewedNotification)
            },
            [Constants.EmailTopics.SubscriptionPaymentFailed] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionPaymentFailed,
                DisplayName = "Subscription Payment Failed",
                Description = "Triggered when a recurring subscription charge fails (dunning alert).",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionPaymentFailedNotification)
            },
            [Constants.EmailTopics.SubscriptionTrialEnding] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionTrialEnding,
                DisplayName = "Subscription Trial Ending",
                Description = "Triggered shortly before a subscription free trial ends and regular billing begins.",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionTrialEndingNotification)
            },
            [Constants.EmailTopics.SubscriptionPaused] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionPaused,
                DisplayName = "Subscription Paused",
                Description = "Triggered when a recurring subscription is paused.",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionPausedNotification)
            },
            [Constants.EmailTopics.SubscriptionResumed] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionResumed,
                DisplayName = "Subscription Resumed",
                Description = "Triggered when a paused or scheduled-cancel subscription resumes active billing.",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionResumedNotification)
            },
            [Constants.EmailTopics.SubscriptionCancelled] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionCancelled,
                DisplayName = "Subscription Cancelled",
                Description = "Triggered when a subscription is cancelled immediately or scheduled to cancel at period end.",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionCancelledNotification)
            },
            [Constants.EmailTopics.SubscriptionEnded] = new EmailTopic
            {
                Topic = Constants.EmailTopics.SubscriptionEnded,
                DisplayName = "Subscription Ended",
                Description = "Triggered when a recurring subscription reaches the end of its lifecycle.",
                Category = "Subscriptions",
                NotificationType = typeof(SubscriptionEndedNotification)
            }
        };
    }

    public IReadOnlyList<EmailTopic> GetAllTopics() => _topics.Values.ToList();

    public EmailTopic? GetTopic(string topic) =>
        _topics.TryGetValue(topic, out var emailTopic) ? emailTopic : null;

    public Type? GetNotificationType(string topic) =>
        _topics.TryGetValue(topic, out var emailTopic) ? emailTopic.NotificationType : null;

    public bool TopicExists(string topic) => _topics.ContainsKey(topic);

    public IEnumerable<IGrouping<string, EmailTopic>> GetTopicsByCategory() =>
        _topics.Values.GroupBy(t => t.Category);
}
