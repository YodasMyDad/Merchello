using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Execution;
using Merchello.Automate.Security;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.ExchangeRates.Notifications;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Notifications.Subscription;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Automate.Extensions;
using Umbraco.Cms.Core.DependencyInjection;

namespace Merchello.Automate.DependencyInjection;

/// <summary>
/// Extension methods for registering Merchello's native Umbraco Automate integration.
/// </summary>
public static class MerchelloAutomateBuilderExtensions
{
    /// <summary>
    /// Registers Merchello's Umbraco Automate notification bridge, granular RBAC authorization middleware,
    /// trigger dispatch authorizer, and configuration options. Triggers and actions decorated with
    /// <c>[Trigger]</c> and <c>[Action]</c> are auto-discovered by Umbraco Automate via <c>IDiscoverable</c>.
    /// </summary>
    public static IUmbracoBuilder AddMerchelloAutomate(this IUmbracoBuilder builder)
    {
        if (builder.Services.Any(s => s.ServiceType == typeof(MerchelloAutomateRegistrationMarker)))
        {
            return builder;
        }

        builder.Services.AddSingleton<MerchelloAutomateRegistrationMarker>();
        builder.Services.AddOptions<MerchelloAutomateOptions>()
            .BindConfiguration(MerchelloAutomateOptions.SectionName);

        builder.Services.TryAddSingleton<IMerchelloAutomateAuthorizer, MerchelloAutomateAuthorizer>();
        builder.Services.AddSingleton<IExternalCustomerDataStore, AutomationRunHistoryDataStore>();

        builder.AutomateActionMiddleware()
            .Append<MerchelloAutomateAuthorizationMiddleware>();

        builder.Services.AddWorkflowStepMiddleware<AutomationLoopRoundStepMiddleware>();

        builder.AutomateTriggerDispatchAuthorizers()
            .Add<MerchelloTriggerDispatchAuthorizer>();

        RegisterBridgeHandlers(builder);

        return builder;
    }

    private static void RegisterBridgeHandlers(IUmbracoBuilder builder)
    {
        // Orders & Invoices
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<OrderStatusChangedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<OrderCustomStatusChangedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<InvoiceSavedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<InvoiceCancelledNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<InvoiceOverdueNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<InvoiceReminderNotification, MerchelloAutomateNotificationBridgeHandler>();

        // Payments
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<PaymentCapturedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<InvoicePaidByEditNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<PaymentRefundedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<PaymentFailedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeOpenedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<PaymentDisputeResolvedNotification, MerchelloAutomateNotificationBridgeHandler>();

        // Shipments & Fulfilment
        builder.AddNotificationAsyncHandler<ShipmentStatusChangedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<FulfilmentSubmittedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<FulfilmentSubmissionFailedNotification, MerchelloAutomateNotificationBridgeHandler>();

        // Inventory, Catalog & Customers
        builder.AddNotificationAsyncHandler<LowStockNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<StockAdjustedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<ProductCreatedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<ProductSavedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CustomerCreatedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CustomerSavedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CustomerErasedNotification, MerchelloAutomateNotificationBridgeHandler>();

        // Checkout, Discounts & Platform
        builder.AddNotificationAsyncHandler<CheckoutAbandonedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedFirstNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedReminderNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CheckoutAbandonedFinalNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CheckoutRecoveredNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<CheckoutRecoveryConvertedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<DiscountCodeAppliedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<DiscountStatusChangedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<DigitalProductDeliveredNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<ExchangeRateFetchFailedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<GiftCardCreatedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<GiftCardRedeemedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderCreatedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<DraftOrderConvertedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionCreatedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionRenewedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionPaymentFailedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionTrialEndingNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionPausedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionResumedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionCancelledNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<SubscriptionEndedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<ReturnRequestedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<ReturnApprovedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<ReturnReceivedNotification, MerchelloAutomateNotificationBridgeHandler>();
        builder.AddNotificationAsyncHandler<ReturnRefundedNotification, MerchelloAutomateNotificationBridgeHandler>();
    }

    private sealed class MerchelloAutomateRegistrationMarker;
}
