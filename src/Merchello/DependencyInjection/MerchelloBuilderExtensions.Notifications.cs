using Merchello.Composers;
using Merchello.Core.Accounting.Handlers;
using Merchello.Core.ApiKeys.Handlers;
using Merchello.Core.Auditing.Handlers;
using Merchello.Core.Caching.Handlers;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Checkout.Handlers;
using Merchello.Core.Data;
using Merchello.Core.Data.Handlers;
using Merchello.Core.DraftOrders.Handlers;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Handlers;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Products.Handlers;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Returns.Handlers;
using Merchello.Core.Seo.Handlers;
using Merchello.Core.Settings.Handlers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Routing;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloNotificationsAndRouting(this IUmbracoBuilder builder)
    {
        // =====================================================
        // Invoice Timeline Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<OrderCustomStatusChangedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ShipmentCreatedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<PaymentVoidedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<PaymentFailedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeOpenedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeResolvedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ReturnRequestedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ReturnApprovedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ReturnRejectedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ReturnReceivedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ReturnRefundedNotification, InvoiceTimelineHandler>();
        builder.AddNotificationAsyncHandler<ReturnStatusChangedNotification, InvoiceTimelineHandler>();

        // =====================================================
        // Compliance Audit Trail Handler (Priority 2000)
        // =====================================================
        // Orders & Invoices
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<OrderCustomStatusChangedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<InvoiceDeletedNotification, AuditTrailHandler>();
        // Payments
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<PaymentVoidedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundFailedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<PaymentFailedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeOpenedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeResolvedNotification, AuditTrailHandler>();
        // Returns (RMA) — StatusChanged covers Approved/Rejected/Received without duplicating rows
        builder.AddNotificationAsyncHandler<ReturnRequestedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<ReturnRefundedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<ReturnStatusChangedNotification, AuditTrailHandler>();
        // Shipments & Inventory
        builder.AddNotificationAsyncHandler<ShipmentCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<ShipmentSavedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<StockAdjustedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<StockReservedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<StockAllocatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<StockReleasedNotification, AuditTrailHandler>();
        // Products & Customers
        builder.AddNotificationAsyncHandler<ProductCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<ProductSavedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<ProductDeletedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<CustomerCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<CustomerSavedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<CustomerDeletedNotification, AuditTrailHandler>();
        // Discounts
        builder.AddNotificationAsyncHandler<DiscountCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<DiscountSavedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<DiscountDeletedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<DiscountCodeAppliedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<DiscountCodeRemovedNotification, AuditTrailHandler>();
        // Gift Cards & Draft Orders
        builder.AddNotificationAsyncHandler<GiftCardCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<GiftCardActivatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<GiftCardRedeemedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<GiftCardReloadedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<GiftCardBalanceAdjustedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<GiftCardSuspendedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<GiftCardCancelledNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderConvertedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderExpiredNotification, AuditTrailHandler>();
        // Subscriptions & Reviews
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionCreatedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionPausedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionResumedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionCancelledNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionEndedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewStatusChangedNotification, AuditTrailHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewDeletedNotification, AuditTrailHandler>();

        // =====================================================
        // Webhook Handlers
        // =====================================================
        // Orders
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<OrderSavedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<OrderCustomStatusChangedNotification, WebhookNotificationHandler>();
        // Invoices
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceDeletedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, WebhookNotificationHandler>();
        // Payments
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentFailedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeOpenedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeResolvedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, AbandonedCheckoutConversionHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, AbandonedCheckoutConversionHandler>();
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, AbandonedCheckoutConversionHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeOpenedNotification, PaymentDisputeOrderHoldHandler>();
        // Products
        builder.AddNotificationAsyncHandler<ProductCreatedNotification, SmartCollectionSyncNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductSavedNotification, SmartCollectionSyncNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductCreatedNotification, ProductUrlHistoryNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductSavedNotification, ProductUrlHistoryNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductDeletedNotification, ProductUrlHistoryNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductSavedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductDeletedNotification, WebhookNotificationHandler>();
        // Customers
        builder.AddNotificationAsyncHandler<CustomerCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomerSavedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomerDeletedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomersMergedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomerErasedNotification, WebhookNotificationHandler>();
        // Shipments
        builder.AddNotificationAsyncHandler<ShipmentCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ShipmentSavedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, WebhookNotificationHandler>();
        // Discounts
        builder.AddNotificationAsyncHandler<DiscountCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<DiscountSavedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<DiscountDeletedNotification, WebhookNotificationHandler>();
        // Inventory
        builder.AddNotificationAsyncHandler<StockAdjustedNotification, BackorderPromotionHandler>();
        builder.AddNotificationAsyncHandler<StockReleasedNotification, BackorderPromotionHandler>();
        builder.AddNotificationAsyncHandler<StockAdjustedNotification, Core.BackInStock.Handlers.BackInStockTriggerHandler>();
        builder.AddNotificationAsyncHandler<StockReleasedNotification, Core.BackInStock.Handlers.BackInStockTriggerHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, BackorderPromotionHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, BackorderPromotionHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, BackorderPromotionHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Aggregate.InvoiceAggregateChangedNotification, BackorderPromotionHandler>();
        builder.AddNotificationAsyncHandler<StockAdjustedNotification, SmartCollectionSyncNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockReservedNotification, SmartCollectionSyncNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockAllocatedNotification, SmartCollectionSyncNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockReleasedNotification, SmartCollectionSyncNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockAdjustedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<LowStockNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockReservedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockAllocatedNotification, WebhookNotificationHandler>();
        // Baskets
        builder.AddNotificationAsyncHandler<BasketCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<BasketItemAddedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<BasketItemRemovedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<BasketItemQuantityChangedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<BasketClearedNotification, WebhookNotificationHandler>();
        // Checkout
        builder.AddNotificationAsyncHandler<CheckoutAbandonedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedFirstNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedReminderNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedFinalNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutRecoveredNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutRecoveryConvertedNotification, WebhookNotificationHandler>();
        // Digital Products
        builder.AddNotificationAsyncHandler<Core.DigitalProducts.Notifications.DigitalProductDeliveredNotification, WebhookNotificationHandler>();
        // Fulfilment
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentSubmittedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentSubmissionFailedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentInventoryUpdatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentProductSyncedNotification, WebhookNotificationHandler>();
        // Gift Cards & Draft Orders
        builder.AddNotificationAsyncHandler<GiftCardCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<GiftCardActivatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<GiftCardRedeemedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<GiftCardReloadedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<GiftCardExpiredNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderLinkSentNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderConvertedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderExpiredNotification, WebhookNotificationHandler>();
        // Subscriptions (P5.1)
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionRenewedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionPaymentFailedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionTrialEndingNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionCancelledNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionPausedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionResumedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionEndedNotification, WebhookNotificationHandler>();
        // Returns (RMA)
        builder.AddNotificationAsyncHandler<ReturnRequestedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnApprovedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnRejectedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnReceivedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnRefundedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnStatusChangedNotification, WebhookNotificationHandler>();
        // Reviews
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewCreatedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewApprovedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewStatusChangedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewRepliedNotification, WebhookNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewDeletedNotification, WebhookNotificationHandler>();

        // =====================================================
        // Search Index Synchronization Handlers (P5.4)
        // =====================================================
        builder.AddNotificationAsyncHandler<ProductCreatedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductSavedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<ProductDeletedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockReservedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockAllocatedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockReleasedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<StockAdjustedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewApprovedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewStatusChangedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewDeletedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceDeletedNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, Core.Search.Handlers.SearchIndexNotificationHandler>();

        // =====================================================
        // Gift Card Purchase & Draft Order Checkout Completion Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, GiftCardPurchaseFulfilmentHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, GiftCardPurchaseFulfilmentHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, GiftCardPurchaseFulfilmentHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, GiftCardPurchaseFulfilmentHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, GiftCardRefundClawbackHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundFailedNotification, GiftCardRefundClawbackHandler>();
        builder.AddNotificationAsyncHandler<PaymentVoidedNotification, GiftCardRefundClawbackHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, GiftCardRefundClawbackHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, GiftCardRefundClawbackHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeOpenedNotification, GiftCardRefundClawbackHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeResolvedNotification, GiftCardRefundClawbackHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, DraftOrderCheckoutCompletionHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, DraftOrderCheckoutCompletionHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, DraftOrderCheckoutCompletionHandler>();
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, DraftOrderCheckoutCompletionHandler>();
        builder.AddNotificationAsyncHandler<InvoiceSavingNotification, Core.Subscriptions.Handlers.SubscriptionRenewalQuoteHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, Core.Subscriptions.Handlers.SubscriptionCheckoutHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, Core.Subscriptions.Handlers.SubscriptionCheckoutHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, Core.Subscriptions.Handlers.SubscriptionCheckoutHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, Core.Subscriptions.Handlers.SubscriptionCheckoutHandler>();

        // =====================================================
        // Payment Link Lifecycle Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, PaymentLinkLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, PaymentLinkLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, PaymentLinkLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, PaymentLinkLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeResolvedNotification, PaymentLinkLifecycleHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, PaymentLinkLifecycleHandler>();

        // =====================================================
        // Digital Product Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, Core.DigitalProducts.Handlers.DigitalProductPaymentHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, Core.DigitalProducts.Handlers.DigitalProductPaymentHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, Core.DigitalProducts.Handlers.DigitalProductPaymentHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Aggregate.InvoiceAggregateChangedNotification, Core.DigitalProducts.Handlers.DigitalProductPaymentHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, Core.DigitalProducts.Handlers.DigitalProductPaymentHandler>();

        // =====================================================
        // Fulfilment Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, FulfilmentOrderSubmissionHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, FulfilmentOrderSubmissionHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, FulfilmentOrderSubmissionHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, FulfilmentHoldReleaseHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, FulfilmentCancellationHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundFailedNotification, FailedRefundFulfilmentHandler>();
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentSubmittedNotification, Core.Fulfilment.Handlers.FulfilmentAutoShipmentHandler>();
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentSubmittedNotification, Core.Fulfilment.Handlers.FulfilmentTimelineHandler>();
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentSubmissionAttemptFailedNotification, Core.Fulfilment.Handlers.FulfilmentTimelineHandler>();
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.FulfilmentSubmissionFailedNotification, Core.Fulfilment.Handlers.FulfilmentTimelineHandler>();

        // =====================================================
        // Tax Transaction Lifecycle Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Aggregate.InvoiceAggregateChangedNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundFailedNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Return.ReturnRefundedNotification, Core.Tax.Handlers.TaxTransactionLifecycleHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundFailedNotification, Core.Tax.Handlers.FailedRefundTaxNoteHandler>();

        // =====================================================
        // UCP Protocol Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<Core.Notifications.Aggregate.InvoiceAggregateChangedNotification, UcpOrderPlacedHandler>();
        builder.AddNotificationAsyncHandler<ProtocolSessionCompletedNotification, UcpOrderWebhookHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, UcpOrderWebhookHandler>();
        builder.AddNotificationAsyncHandler<ShipmentCreatedNotification, UcpOrderWebhookHandler>();
        builder.AddNotificationAsyncHandler<ShipmentSavedNotification, UcpOrderWebhookHandler>();
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, UcpOrderWebhookHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, UcpOrderWebhookHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundFailedNotification, UcpOrderWebhookHandler>();

        // =====================================================
        // Email Handlers
        // =====================================================
        // Orders
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<OrderCustomStatusChangedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, EmailNotificationHandler>();
        // Payments
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentFailedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, EmailNotificationHandler>();
        // Customers
        builder.AddNotificationAsyncHandler<CustomerCreatedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomerSavedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomerPasswordResetRequestedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomerAccountActivationRequestedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CustomerMarketingConfirmationRequestedNotification, EmailNotificationHandler>();
        // Shipments
        builder.AddNotificationAsyncHandler<ShipmentCreatedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<ShipmentSavedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, EmailNotificationHandler>();
        // Invoices
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceDeletedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceReminderNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<InvoiceOverdueNotification, EmailNotificationHandler>();
        // Inventory
        builder.AddNotificationAsyncHandler<LowStockNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<BackInStockNotification, EmailNotificationHandler>();
        // Checkout
        builder.AddNotificationAsyncHandler<CheckoutAbandonedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedFirstNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedReminderNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedFinalNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutRecoveredNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<CheckoutRecoveryConvertedNotification, EmailNotificationHandler>();
        // Digital Products
        builder.AddNotificationAsyncHandler<Core.DigitalProducts.Notifications.DigitalProductDeliveredNotification, EmailNotificationHandler>();
        // Fulfilment
        builder.AddNotificationAsyncHandler<Core.Fulfilment.Notifications.SupplierOrderNotification, EmailNotificationHandler>();
        // Gift Cards & Draft Orders
        builder.AddNotificationAsyncHandler<GiftCardActivatedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<GiftCardExpiringNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderLinkSentNotification, EmailNotificationHandler>();
        // Returns (RMA)
        builder.AddNotificationAsyncHandler<ReturnRequestedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnApprovedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnRejectedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnReceivedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnRefundedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<ReturnStatusChangedNotification, EmailNotificationHandler>();
        // Subscriptions
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionCreatedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionRenewedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionPaymentFailedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionTrialEndingNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionPausedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionResumedNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionCancelledNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<Core.Notifications.Subscription.SubscriptionEndedNotification, EmailNotificationHandler>();
        // Reviews
        builder.AddNotificationAsyncHandler<Core.Notifications.Reviews.ReviewInvitationEmailNotification, EmailNotificationHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, Core.Reviews.Handlers.ReviewInvitationTriggerHandler>();
        builder.AddNotificationAsyncHandler<ShipmentCreatedNotification, Core.Reviews.Handlers.ReviewInvitationTriggerHandler>();
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, Core.Reviews.Handlers.ReviewInvitationTriggerHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, Core.Reviews.Handlers.ReviewInvitationTriggerHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, Core.Reviews.Handlers.ReviewInvitationTriggerHandler>();

        // =====================================================
        // Order Status Email Enrichment Handler (Priority 2050)
        // =====================================================
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<InvoiceReminderNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<InvoiceOverdueNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<OrderCustomStatusChangedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<ShipmentCreatedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, OrderStatusEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<ShipmentSavedNotification, OrderStatusEmailEnrichmentHandler>();

        // =====================================================
        // Upsell Handlers
        // =====================================================
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, UpsellEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, UpsellEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, UpsellEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, UpsellEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, UpsellEmailEnrichmentHandler>();
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, UpsellConversionHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, PaymentPostPurchaseHandler>();
        builder.AddNotificationAsyncHandler<PaymentFailedNotification, PostPurchaseChargeFailedHandler>();
        builder.AddNotificationAsyncHandler<BasketItemAddedNotification, AutoAddUpsellHandler>();
        builder.AddNotificationAsyncHandler<BasketItemQuantityChangedNotification, AutoAddUpsellHandler>();
        builder.AddNotificationAsyncHandler<BasketItemRemovedNotification, AutoAddUpsellHandler>();
        builder.AddNotificationAsyncHandler<BasketItemRemovedNotification, AutoAddRemovalTracker>();

        // =====================================================
        // Startup & Umbraco Security Handlers
        // =====================================================
        // Primary startup pass runs on UmbracoApplicationStartingNotification (truly async, awaited during
        // CoreRuntime.StartAsync BEFORE Kestrel accepts traffic on cold boot and BEFORE content routing is
        // marked ready on restarts). Backoffice access handlers still run first because they only touch
        // Umbraco's own services. Every step is bounded by StartupStepGuard and records completion in
        // IMerchelloStartupState; the matching UmbracoApplicationStartedNotification registrations act as a
        // zero-cost no-op for completed steps and automatically retry only any step that failed or timed out.
        builder.Services.AddSingleton<MerchelloDataTypeInitializer>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStoppingNotification, ResetMerchelloStartupStateHandler>();

        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureAdminSectionAccessHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureMerchelloPermissionsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, RunMerchMigration>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureApiKeyGiftCardPermissionsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureMcpGiftCardPermissionsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureBuiltInPaymentProvidersHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureDefaultReturnReasonsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureProductVendorAndTagsBackfillHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, EnsureProductCollectionSlugBackfillHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, InitializeMerchelloDataTypesHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, LogStoreConfigurationDiagnosticsHandler>();

        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureAdminSectionAccessHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureMerchelloPermissionsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, RunMerchMigration>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureApiKeyGiftCardPermissionsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureMcpGiftCardPermissionsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureBuiltInPaymentProvidersHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureDefaultReturnReasonsHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureProductVendorAndTagsBackfillHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, EnsureProductCollectionSlugBackfillHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, InitializeMerchelloDataTypesHandler>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, LogStoreConfigurationDiagnosticsHandler>();

        builder.AddNotificationAsyncHandler<UserGroupSavingNotification, MerchelloUserGroupPrivilegeGuardHandler>();
        builder.AddNotificationHandler<MerchelloCacheRefresherNotification, MerchelloProviderCacheInvalidationHandler>();

        // =====================================================
        // Content Finders
        // =====================================================
        var merchelloSettings = new MerchelloSettings();
        builder.Config.GetSection("Merchello").Bind(merchelloSettings);

        if (merchelloSettings.EnableProductRendering)
        {
            builder.ContentFinders().InsertAfter<ContentFinderByUrlNew, ProductContentFinder>();

            if (merchelloSettings.EnableCheckout)
            {
                builder.ContentFinders().InsertAfter<ProductContentFinder, CheckoutContentFinder>();
            }
        }
        else if (merchelloSettings.EnableCheckout)
        {
            builder.ContentFinders().InsertAfter<ContentFinderByUrlNew, CheckoutContentFinder>();
        }

        // Fallback URL redirect finder runs last (after Umbraco pages, products, checkout, and URL aliases)
        builder.ContentFinders().Append<UrlRedirectContentFinder>();

        return builder;
    }
}
