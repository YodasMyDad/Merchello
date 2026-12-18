using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.BasketNotifications;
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
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Webhooks.Handlers;

/// <summary>
/// Notification handler that bridges internal Merchello notifications to external webhook deliveries.
/// Runs at priority 2200 (after timeline logging and email) to ensure data is finalized before dispatch.
/// </summary>
[NotificationHandlerPriority(2200)]
public class WebhookNotificationHandler(
    IWebhookService webhookService,
#pragma warning disable CS9113 // Retained for binary/DI constructor compatibility
    IOptions<WebhookSettings> options,
#pragma warning restore CS9113
    ILogger<WebhookNotificationHandler> logger,
    IPaymentService? paymentService = null,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IInvoiceService? invoiceService = null,
    IAbandonedCheckoutService? abandonedCheckoutService = null)
    : INotificationAsyncHandler<OrderCreatedNotification>,
      INotificationAsyncHandler<OrderSavedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<OrderCustomStatusChangedNotification>,
      INotificationAsyncHandler<InvoiceSavedNotification>,
      INotificationAsyncHandler<InvoiceDeletedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<ProductCreatedNotification>,
      INotificationAsyncHandler<ProductSavedNotification>,
      INotificationAsyncHandler<ProductDeletedNotification>,
      INotificationAsyncHandler<CustomerCreatedNotification>,
      INotificationAsyncHandler<CustomerSavedNotification>,
      INotificationAsyncHandler<CustomerDeletedNotification>,
      INotificationAsyncHandler<CustomersMergedNotification>,
      INotificationAsyncHandler<CustomerErasedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentSavedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<DiscountCreatedNotification>,
      INotificationAsyncHandler<DiscountSavedNotification>,
      INotificationAsyncHandler<DiscountDeletedNotification>,
      INotificationAsyncHandler<StockAdjustedNotification>,
      INotificationAsyncHandler<LowStockNotification>,
      INotificationAsyncHandler<StockReservedNotification>,
      INotificationAsyncHandler<StockAllocatedNotification>,
      INotificationAsyncHandler<BasketCreatedNotification>,
      INotificationAsyncHandler<BasketItemAddedNotification>,
      INotificationAsyncHandler<BasketItemRemovedNotification>,
      INotificationAsyncHandler<BasketItemQuantityChangedNotification>,
      INotificationAsyncHandler<BasketClearedNotification>,
      INotificationAsyncHandler<CheckoutAbandonedNotification>,
      INotificationAsyncHandler<CheckoutAbandonedFirstNotification>,
      INotificationAsyncHandler<CheckoutAbandonedReminderNotification>,
      INotificationAsyncHandler<CheckoutAbandonedFinalNotification>,
      INotificationAsyncHandler<CheckoutRecoveredNotification>,
      INotificationAsyncHandler<CheckoutRecoveryConvertedNotification>,
      INotificationAsyncHandler<DigitalProductDeliveredNotification>,
      INotificationAsyncHandler<FulfilmentSubmittedNotification>,
      INotificationAsyncHandler<FulfilmentSubmissionFailedNotification>,
      INotificationAsyncHandler<FulfilmentInventoryUpdatedNotification>,
      INotificationAsyncHandler<FulfilmentProductSyncedNotification>,
      INotificationAsyncHandler<GiftCardCreatedNotification>,
      INotificationAsyncHandler<GiftCardActivatedNotification>,
      INotificationAsyncHandler<GiftCardRedeemedNotification>,
      INotificationAsyncHandler<GiftCardReloadedNotification>,
      INotificationAsyncHandler<GiftCardExpiredNotification>,
      INotificationAsyncHandler<DraftOrderCreatedNotification>,
      INotificationAsyncHandler<DraftOrderLinkSentNotification>,
      INotificationAsyncHandler<DraftOrderConvertedNotification>,
      INotificationAsyncHandler<DraftOrderExpiredNotification>,
      INotificationAsyncHandler<SubscriptionCreatedNotification>,
      INotificationAsyncHandler<SubscriptionRenewedNotification>,
      INotificationAsyncHandler<SubscriptionPaymentFailedNotification>,
      INotificationAsyncHandler<SubscriptionTrialEndingNotification>,
      INotificationAsyncHandler<SubscriptionCancelledNotification>,
      INotificationAsyncHandler<SubscriptionPausedNotification>,
      INotificationAsyncHandler<SubscriptionResumedNotification>,
      INotificationAsyncHandler<SubscriptionEndedNotification>,
      INotificationAsyncHandler<ReturnRequestedNotification>,
      INotificationAsyncHandler<ReturnApprovedNotification>,
      INotificationAsyncHandler<ReturnRejectedNotification>,
      INotificationAsyncHandler<ReturnReceivedNotification>,
      INotificationAsyncHandler<ReturnRefundedNotification>,
      INotificationAsyncHandler<ReturnStatusChangedNotification>
{
    private const string WebhooksQueuedStateKey = "WebhooksQueued";
    private const string LastWebhookDeliveryIdStateKey = "LastWebhookDeliveryId";

    #region Orders

    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.OrderCreated, notification, new
        {
            notification.Order.Id,
            notification.Order.InvoiceId,
            notification.Order.Status,
            notification.Order.DateCreated
        }, notification.Order.Id, "Order", token => ResolveOrderStoreScopeTargetAsync(notification.Order, token), ct);

    public Task HandleAsync(OrderSavedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.OrderUpdated, notification, new
        {
            notification.Order.Id,
            notification.Order.InvoiceId,
            notification.Order.Status,
            notification.Order.DateUpdated
        }, notification.Order.Id, "Order", token => ResolveOrderStoreScopeTargetAsync(notification.Order, token), ct);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.OrderStatusChanged, notification, new
        {
            Order = new
            {
                notification.Order.Id,
                notification.Order.InvoiceId,
                notification.Order.Status
            },
            PreviousStatus = notification.OldStatus.ToString(),
            NewStatus = notification.NewStatus.ToString(),
            notification.Reason
        }, notification.Order.Id, "Order", token => ResolveOrderStoreScopeTargetAsync(notification.Order, token), ct);

    public async Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken ct)
    {
        try
        {
            var payload = new
            {
                Order = new
                {
                    notification.Order.Id,
                    notification.Order.InvoiceId,
                    notification.Order.Status
                },
                PreviousCustomStatus = notification.PreviousStatus == null ? null : new
                {
                    notification.PreviousStatus.Id,
                    notification.PreviousStatus.Alias,
                    notification.PreviousStatus.Name,
                    notification.PreviousStatus.ColorHex
                },
                NewCustomStatus = notification.NewStatus == null ? null : new
                {
                    notification.NewStatus.Id,
                    notification.NewStatus.Alias,
                    notification.NewStatus.Name,
                    notification.NewStatus.ColorHex
                },
                notification.Reason
            };

            var storeScopeTarget = await ResolveOrderStoreScopeTargetAsync(notification.Order, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);

            await DispatchInActiveScopeAsync(Constants.WebhookTopics.OrderCustomStatusChanged, notification, payload, notification.Order.Id, "Order", ct);

            var customTopic = notification.NewStatus?.TriggerWebhookTopic;
            if (!string.IsNullOrWhiteSpace(customTopic) &&
                !string.Equals(customTopic, Constants.WebhookTopics.OrderCustomStatusChanged, StringComparison.OrdinalIgnoreCase))
            {
                await DispatchInActiveScopeAsync(customTopic, notification, payload, notification.Order.Id, "Order", ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to dispatch custom status webhook for order {OrderId}", notification.Order.Id);
        }
    }

    #endregion

    #region Invoices

    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.InvoiceCreated, notification, new
        {
            notification.Invoice.Id,
            notification.Invoice.InvoiceNumber,
            notification.Invoice.CurrencyCode,
            notification.Invoice.StoreCurrencyCode,
            notification.Invoice.Total,
            notification.Invoice.TotalInStoreCurrency,
            notification.Invoice.PricingExchangeRate,
            notification.Invoice.DateCreated
        }, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    public Task HandleAsync(InvoiceDeletedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.InvoiceDeleted, notification, new
        {
            notification.Invoice.Id,
            notification.Invoice.InvoiceNumber
        }, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.OrderCancelled, notification, new
        {
            notification.Invoice.Id,
            notification.Invoice.InvoiceNumber,
            notification.Reason
        }, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    #endregion

    #region Payments

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => HandlePaymentSettledWebhookAsync(notification, notification.Payment, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => HandlePaymentSettledWebhookAsync(notification, notification.Payment, ct);

    private async Task HandlePaymentSettledWebhookAsync(MerchelloNotification notification, Accounting.Models.Payment payment, CancellationToken ct)
    {
        if (!payment.PaymentSuccess || payment.PaymentType != PaymentType.Payment)
        {
            return;
        }

        if (paymentService != null)
        {
            try
            {
                var status = await paymentService.GetInvoicePaymentStatusAsync(payment.InvoiceId, ct);
                if (status != InvoicePaymentStatus.Paid)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to verify invoice payment status before dispatching invoice.paid webhook for invoice {InvoiceId}", payment.InvoiceId);
                return;
            }
        }

        await DispatchScopedAsync(Constants.WebhookTopics.InvoicePaid, notification, new
        {
            payment.Id,
            payment.InvoiceId,
            payment.Amount,
            payment.CurrencyCode,
            payment.AmountInStoreCurrency,
            payment.PaymentSuccess,
            payment.PaymentProviderAlias
        }, payment.InvoiceId, "Invoice", token => ResolvePaymentStoreScopeTargetAsync(payment, token), ct);
    }

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.InvoiceRefunded, notification, new
        {
            notification.RefundPayment.Id,
            notification.RefundPayment.InvoiceId,
            notification.RefundAmount,
            notification.RefundPayment.CurrencyCode,
            notification.RefundPayment.AmountInStoreCurrency,
            notification.RefundReason
        }, notification.RefundPayment.InvoiceId, "Invoice", token => ResolvePaymentStoreScopeTargetAsync(notification.RefundPayment, token), ct);

    #endregion

    #region Products

    public Task HandleAsync(ProductCreatedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.ProductCreated, notification, new
        {
            notification.Product.Id,
            Name = notification.Product.RootName
        }, notification.Product.Id, "ProductRoot", ct);

    public Task HandleAsync(ProductSavedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.ProductUpdated, notification, new
        {
            notification.Product.Id,
            Name = notification.Product.RootName
        }, notification.Product.Id, "ProductRoot", ct);

    public Task HandleAsync(ProductDeletedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.ProductDeleted, notification, new
        {
            Id = notification.ProductId,
            Name = notification.ProductName
        }, notification.ProductId, "ProductRoot", ct);

    #endregion

    #region Customers

    public Task HandleAsync(CustomerCreatedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.CustomerCreated, notification, new
        {
            notification.Customer.Id,
            notification.Customer.Email,
            notification.Customer.FirstName,
            notification.Customer.LastName,
            notification.Customer.DateCreated
        }, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerSavedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.CustomerUpdated, notification, new
        {
            notification.Customer.Id,
            notification.Customer.Email,
            notification.Customer.FirstName,
            notification.Customer.LastName,
            notification.Customer.DateUpdated
        }, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerDeletedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.CustomerDeleted, notification, new
        {
            notification.Customer.Id,
            notification.Customer.Email
        }, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomersMergedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.CustomerMerged, notification, new
        {
            notification.SourceCustomerId,
            TargetCustomerId = notification.TargetCustomer.Id,
            notification.Result.InvoicesTransferred,
            notification.Result.MergedAtUtc
        }, notification.TargetCustomer.Id, "Customer", ct);

    public Task HandleAsync(CustomerErasedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.CustomerErased, notification, new
        {
            notification.CustomerId,
            notification.AnonymizedAtUtc,
            notification.LinkedMemberDeleted,
            notification.InvoicesPreservedAndScrubbed
        }, notification.CustomerId, "Customer", ct);

    #endregion

    #region Shipments

    public Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.ShipmentCreated, notification, new
        {
            notification.Shipment.Id,
            notification.Shipment.OrderId,
            Status = notification.Shipment.Status.ToString(),
            notification.Shipment.Carrier,
            notification.Shipment.TrackingNumber,
            notification.Shipment.TrackingUrl,
            notification.Shipment.ShippedDate,
            notification.Shipment.ActualDeliveryDate,
            notification.Shipment.DateCreated
        }, notification.Shipment.Id, "Shipment", token => ResolveShipmentStoreScopeTargetAsync(notification.Shipment, token), ct);

    public Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.ShipmentUpdated, notification, new
        {
            notification.Shipment.Id,
            notification.Shipment.OrderId,
            Status = notification.Shipment.Status.ToString(),
            notification.Shipment.Carrier,
            notification.Shipment.TrackingNumber,
            notification.Shipment.TrackingUrl,
            notification.Shipment.ShippedDate,
            notification.Shipment.ActualDeliveryDate,
            notification.Shipment.DateCreated
        }, notification.Shipment.Id, "Shipment", token => ResolveShipmentStoreScopeTargetAsync(notification.Shipment, token), ct);

    public Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.ShipmentStatusChanged, notification, new
        {
            notification.Shipment.Id,
            notification.Shipment.OrderId,
            ShipmentType = notification.Shipment.ShipmentType.ToString(),
            PreviousStatus = notification.OldStatus.ToString(),
            NewStatus = notification.NewStatus.ToString(),
            Status = notification.Shipment.Status.ToString(),
            notification.Shipment.Carrier,
            notification.Shipment.TrackingNumber,
            notification.Shipment.TrackingUrl,
            notification.Shipment.ShippedDate,
            notification.Shipment.ActualDeliveryDate,
            notification.Shipment.ReadyForPickupDate,
            notification.Shipment.PickedUpDate,
            notification.Shipment.PickedUpBy
        }, notification.Shipment.Id, "Shipment", token => ResolveShipmentStoreScopeTargetAsync(notification.Shipment, token), ct);

    #endregion

    #region Discounts

    public Task HandleAsync(DiscountCreatedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DiscountCreated, notification, new
        {
            notification.Discount.Id,
            notification.Discount.Name,
            notification.Discount.Code,
            notification.Discount.Category,
            notification.Discount.Status
        }, notification.Discount.Id, "Discount", notification.Discount.StoreId, ct);

    public Task HandleAsync(DiscountSavedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DiscountUpdated, notification, new
        {
            notification.Discount.Id,
            notification.Discount.Name,
            notification.Discount.Code,
            notification.Discount.Category,
            notification.Discount.Status
        }, notification.Discount.Id, "Discount", notification.Discount.StoreId, ct);

    public Task HandleAsync(DiscountDeletedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DiscountDeleted, notification, new
        {
            notification.Discount.Id,
            notification.Discount.Name,
            notification.Discount.Code
        }, notification.Discount.Id, "Discount", notification.Discount.StoreId, ct);

    #endregion

    #region Inventory

    public Task HandleAsync(StockAdjustedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.InventoryAdjusted, notification, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.PreviousStock,
            notification.NewStock,
            notification.Reason
        }, notification.ProductId, "Product", ct);

    public Task HandleAsync(LowStockNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.InventoryLowStock, notification, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.CurrentStock,
            notification.Threshold
        }, notification.ProductId, "Product", ct);

    public Task HandleAsync(StockReservedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.InventoryReserved, notification, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.Quantity,
            notification.RemainingAvailable
        }, notification.ProductId, "Product", ct);

    public Task HandleAsync(StockAllocatedNotification notification, CancellationToken ct)
        => DispatchAmbientAsync(Constants.WebhookTopics.InventoryAllocated, notification, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.Quantity,
            notification.RemainingStock
        }, notification.ProductId, "Product", ct);

    #endregion

    #region Baskets

    public Task HandleAsync(BasketCreatedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketCreated, notification, storeCurrencyCode => new
        {
            notification.Basket.Id,
            notification.Basket.CustomerId,
            notification.Basket.Currency,
            DisplayCurrencyCode = notification.Basket.Currency,
            StoreCurrencyCode = storeCurrencyCode,
            notification.Basket.SubTotal,
            notification.Basket.Total,
            notification.Basket.DateCreated
        }, notification.Basket.Id, "Basket", notification.Basket.StoreId, ct);

    public Task HandleAsync(BasketItemAddedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, notification, storeCurrencyCode => new
        {
            notification.Basket.Id,
            Event = "item.added",
            Item = new
            {
                notification.Item.Id,
                notification.Item.ProductId,
                notification.Item.Sku,
                notification.Item.Name,
                notification.Item.Quantity
            },
            DisplayCurrencyCode = notification.Basket.Currency,
            StoreCurrencyCode = storeCurrencyCode,
            notification.Basket.SubTotal,
            notification.Basket.Total,
            notification.Basket.DateUpdated
        }, notification.Basket.Id, "Basket", notification.Basket.StoreId, ct);

    public Task HandleAsync(BasketItemRemovedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, notification, storeCurrencyCode => new
        {
            notification.Basket.Id,
            Event = "item.removed",
            Item = new
            {
                notification.Item.Id,
                notification.Item.ProductId,
                notification.Item.Sku,
                notification.Item.Name,
                notification.Item.Quantity
            },
            DisplayCurrencyCode = notification.Basket.Currency,
            StoreCurrencyCode = storeCurrencyCode,
            notification.Basket.SubTotal,
            notification.Basket.Total,
            notification.Basket.DateUpdated
        }, notification.Basket.Id, "Basket", notification.Basket.StoreId, ct);

    public Task HandleAsync(BasketItemQuantityChangedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, notification, storeCurrencyCode => new
        {
            notification.Basket.Id,
            Event = "item.quantity_changed",
            Item = new
            {
                notification.Item.Id,
                notification.Item.ProductId,
                notification.Item.Sku,
                notification.Item.Name,
                notification.Item.Quantity
            },
            notification.OldQuantity,
            notification.NewQuantity,
            DisplayCurrencyCode = notification.Basket.Currency,
            StoreCurrencyCode = storeCurrencyCode,
            notification.Basket.SubTotal,
            notification.Basket.Total,
            notification.Basket.DateUpdated
        }, notification.Basket.Id, "Basket", notification.Basket.StoreId, ct);

    private async Task DispatchWithStoreCurrencyAsync<T>(
        string topic,
        MerchelloNotification notification,
        Func<string?, T> payloadFactory,
        Guid entityId,
        string entityType,
        Guid? entityStoreId,
        CancellationToken ct) where T : class
    {
        try
        {
            var storeScopeTarget = await ResolveEntityStoreScopeTargetAsync(entityStoreId, ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            var storeCurrencyCode = await ResolveStoreCurrencyCodeAsync(ct);
            await DispatchCoreAsync(topic, notification, payloadFactory(storeCurrencyCode), entityId, entityType, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to dispatch webhook for topic {Topic}, entity {EntityId}", topic, entityId);
        }
    }

    public Task HandleAsync(BasketClearedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, notification, storeCurrencyCode => new
        {
            notification.Basket.Id,
            Event = "basket.cleared",
            notification.Basket.CustomerId,
            notification.Basket.Currency,
            DisplayCurrencyCode = notification.Basket.Currency,
            StoreCurrencyCode = storeCurrencyCode,
            notification.Basket.SubTotal,
            notification.Basket.Total,
            notification.Basket.DateUpdated
        }, notification.Basket.Id, "Basket", notification.Basket.StoreId, ct);

    #endregion

    #region Checkout

    public Task HandleAsync(CheckoutAbandonedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.CheckoutAbandoned, notification, new
        {
            notification.AbandonedCheckoutId,
            notification.BasketId,
            notification.CustomerEmail,
            notification.CustomerName,
            notification.BasketTotal,
            notification.CurrencyCode
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", token => ResolveAbandonedCheckoutStoreScopeTargetAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutAbandonedFirstNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.CheckoutAbandonedFirst, notification, new
        {
            notification.AbandonedCheckoutId,
            notification.BasketId,
            notification.CustomerEmail,
            notification.CustomerName,
            notification.BasketTotal,
            notification.CurrencyCode,
            notification.RecoveryLink,
            notification.EmailSequenceNumber,
            notification.ItemCount
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", token => ResolveAbandonedCheckoutStoreScopeTargetAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutAbandonedReminderNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.CheckoutAbandonedReminder, notification, new
        {
            notification.AbandonedCheckoutId,
            notification.BasketId,
            notification.CustomerEmail,
            notification.CustomerName,
            notification.BasketTotal,
            notification.CurrencyCode,
            notification.RecoveryLink,
            notification.EmailSequenceNumber,
            notification.ItemCount
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", token => ResolveAbandonedCheckoutStoreScopeTargetAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutAbandonedFinalNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.CheckoutAbandonedFinal, notification, new
        {
            notification.AbandonedCheckoutId,
            notification.BasketId,
            notification.CustomerEmail,
            notification.CustomerName,
            notification.BasketTotal,
            notification.CurrencyCode,
            notification.RecoveryLink,
            notification.EmailSequenceNumber,
            notification.ItemCount
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", token => ResolveAbandonedCheckoutStoreScopeTargetAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutRecoveredNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.CheckoutRecovered, notification, new
        {
            notification.AbandonedCheckoutId,
            notification.BasketId,
            notification.CustomerEmail,
            notification.BasketTotal,
            notification.CurrencyCode,
            notification.OriginalAbandonmentDate
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", token => ResolveAbandonedCheckoutStoreScopeTargetAsync(notification.AbandonedCheckoutId, token), ct);

    public Task HandleAsync(CheckoutRecoveryConvertedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.CheckoutConverted, notification, new
        {
            notification.AbandonedCheckoutId,
            notification.InvoiceId,
            notification.CustomerEmail,
            notification.OrderTotal,
            notification.CurrencyCode,
            notification.OriginalAbandonmentDate,
            notification.RecoveredDate
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", token => ResolveCheckoutRecoveryConvertedStoreScopeTargetAsync(notification.InvoiceId, notification.AbandonedCheckoutId, token), ct);

    #endregion

    #region Digital Products

    public Task HandleAsync(DigitalProductDeliveredNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DigitalDelivered, notification, new
        {
            InvoiceId = notification.Invoice.Id,
            InvoiceNumber = notification.Invoice.InvoiceNumber,
            CustomerEmail = notification.Invoice.BillingAddress?.Email,
            DownloadLinkCount = notification.DownloadLinks.Count,
            DownloadLinks = notification.DownloadLinks.Select(l => new
            {
                l.Id,
                l.FileName,
                l.DownloadUrl,
                l.ExpiresUtc,
                l.MaxDownloads
            })
        }, notification.Invoice.Id, "Invoice", notification.Invoice.StoreId, ct);

    #endregion

    #region Fulfilment

    public Task HandleAsync(FulfilmentSubmittedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.FulfilmentSubmitted, notification, new
        {
            OrderId = notification.Order.Id,
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            ProviderReference = notification.ProviderReference,
            SubmittedAt = notification.Order.FulfilmentSubmittedAt
        }, notification.Order.Id, "Order", token => ResolveOrderStoreScopeTargetAsync(notification.Order, token, notification.ProviderConfiguration.StoreId), ct);

    public Task HandleAsync(FulfilmentSubmissionFailedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.FulfilmentFailed, notification, new
        {
            OrderId = notification.Order.Id,
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            notification.ErrorMessage,
            notification.RetryCount
        }, notification.Order.Id, "Order", token => ResolveOrderStoreScopeTargetAsync(notification.Order, token, notification.ProviderConfiguration.StoreId), ct);

    public Task HandleAsync(FulfilmentInventoryUpdatedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.FulfilmentInventoryUpdated, notification, new
        {
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            notification.SyncLog.ItemsProcessed,
            notification.SyncLog.ItemsSucceeded,
            notification.SyncLog.ItemsFailed,
            notification.SyncLog.CompletedAt
        }, notification.ProviderConfiguration.Id, "FulfilmentProviderConfiguration", token => ResolveProviderConfigurationStoreScopeTargetAsync(notification.ProviderConfiguration.StoreId, token), ct);

    public Task HandleAsync(FulfilmentProductSyncedNotification notification, CancellationToken ct)
        => DispatchScopedAsync(Constants.WebhookTopics.FulfilmentProductSynced, notification, new
        {
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            notification.SyncLog.ItemsProcessed,
            notification.SyncLog.ItemsSucceeded,
            notification.SyncLog.ItemsFailed,
            notification.SyncLog.CompletedAt
        }, notification.ProviderConfiguration.Id, "FulfilmentProviderConfiguration", token => ResolveProviderConfigurationStoreScopeTargetAsync(notification.ProviderConfiguration.StoreId, token), ct);

    #endregion

    #region Gift Cards

    public Task HandleAsync(GiftCardCreatedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.GiftCardCreated, notification, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.GiftCard.InitialBalance,
            notification.GiftCard.CurrentBalance,
            notification.GiftCard.CurrencyCode,
            Status = notification.GiftCard.Status.ToString(),
            notification.GiftCard.DateCreated
        }, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    public Task HandleAsync(GiftCardActivatedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.GiftCardActivated, notification, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.GiftCard.CurrentBalance,
            notification.GiftCard.CurrencyCode,
            Status = notification.GiftCard.Status.ToString()
        }, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    public Task HandleAsync(GiftCardRedeemedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.GiftCardRedeemed, notification, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.Transaction.Amount,
            notification.Transaction.BalanceAfter,
            notification.GiftCard.CurrencyCode,
            notification.Transaction.InvoiceId,
            notification.Transaction.DateCreated
        }, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    public Task HandleAsync(GiftCardReloadedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.GiftCardReloaded, notification, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.Transaction.Amount,
            notification.Transaction.BalanceAfter,
            notification.GiftCard.CurrencyCode,
            notification.Transaction.DateCreated
        }, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    public Task HandleAsync(GiftCardExpiredNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.GiftCardExpired, notification, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.ExpiredBalance,
            notification.GiftCard.CurrencyCode
        }, notification.GiftCard.Id, "GiftCard", notification.GiftCard.StoreId, ct);

    private static string MaskGiftCardCode(string? code) =>
        string.IsNullOrEmpty(code) || code.Length <= 4 ? "****" : $"****-{code[^4..]}";

    #endregion

    #region Draft Orders

    public Task HandleAsync(DraftOrderCreatedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DraftOrderCreated, notification, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            Status = notification.DraftOrder.Status.ToString(),
            notification.DraftOrder.Total,
            notification.DraftOrder.CurrencyCode,
            notification.DraftOrder.DateCreated
        }, notification.DraftOrder.Id, "DraftOrder", notification.DraftOrder.StoreId, ct);

    public Task HandleAsync(DraftOrderLinkSentNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DraftOrderLinkSent, notification, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            notification.PaymentLinkUrl,
            notification.ExpiresAtUtc
        }, notification.DraftOrder.Id, "DraftOrder", notification.DraftOrder.StoreId, ct);

    public Task HandleAsync(DraftOrderConvertedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DraftOrderConverted, notification, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            notification.InvoiceId,
            notification.InvoiceNumber
        }, notification.DraftOrder.Id, "DraftOrder", notification.DraftOrder.StoreId, ct);

    public Task HandleAsync(DraftOrderExpiredNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.DraftOrderExpired, notification, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            Status = notification.DraftOrder.Status.ToString()
        }, notification.DraftOrder.Id, "DraftOrder", notification.DraftOrder.StoreId, ct);

    #endregion

    #region Subscriptions

    public Task HandleAsync(SubscriptionCreatedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionCreated, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString(),
            notification.Subscription.Amount,
            notification.Subscription.CurrencyCode,
            notification.Subscription.CustomerId,
            notification.Subscription.DateCreated
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionRenewedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionRenewed, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            InvoiceId = notification.RenewalInvoice?.Id,
            notification.Subscription.Amount,
            notification.Subscription.CurrencyCode,
            notification.Subscription.CurrentPeriodEnd
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId ?? notification.RenewalInvoice?.StoreId, ct);

    public Task HandleAsync(SubscriptionPaymentFailedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionPaymentFailed, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString(),
            Reason = notification.FailureReason
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionTrialEndingNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionTrialEnding, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString(),
            notification.Subscription.TrialEndsAt,
            notification.Subscription.CustomerId
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionCancelledNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionCancelled, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString(),
            notification.Reason,
            notification.Subscription.CancelAtPeriodEnd
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionPausedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionPaused, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString()
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionResumedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionResumed, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString()
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    public Task HandleAsync(SubscriptionEndedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.SubscriptionEnded, notification, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString()
        }, notification.Subscription.Id, "Subscription", notification.Subscription.StoreId, ct);

    #endregion

    #region Returns

    public Task HandleAsync(ReturnRequestedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.ReturnRequested, notification, new
        {
            notification.Return.Id,
            notification.Return.RmaNumber,
            notification.Return.InvoiceId,
            notification.Return.CustomerId,
            Status = notification.Return.Status.ToString(),
            ReturnType = notification.Return.ReturnType.ToString(),
            notification.Return.RefundAmount,
            notification.Return.CurrencyCode,
            ItemCount = notification.Return.LineItems?.Sum(li => li.QuantityRequested) ?? 0,
            notification.Return.DateRequested
        }, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnApprovedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.ReturnApproved, notification, new
        {
            notification.Return.Id,
            notification.Return.RmaNumber,
            notification.Return.InvoiceId,
            Status = notification.Return.Status.ToString(),
            ReturnType = notification.Return.ReturnType.ToString(),
            notification.Return.ApprovedBy,
            notification.Return.Carrier,
            notification.Return.TrackingNumber,
            notification.Return.DateApproved
        }, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnRejectedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.ReturnRejected, notification, new
        {
            notification.Return.Id,
            notification.Return.RmaNumber,
            notification.Return.InvoiceId,
            Status = notification.Return.Status.ToString(),
            notification.RejectionReason,
            notification.Return.DateRejected
        }, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnReceivedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.ReturnReceived, notification, new
        {
            notification.Return.Id,
            notification.Return.RmaNumber,
            notification.Return.InvoiceId,
            Status = notification.Return.Status.ToString(),
            ReceivedQuantity = notification.Return.LineItems?.Sum(li => li.QuantityReceived) ?? 0,
            notification.Return.RefundAmount,
            notification.Return.CurrencyCode,
            notification.Return.DateReceived
        }, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnRefundedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.ReturnRefunded, notification, new
        {
            notification.Return.Id,
            notification.Return.RmaNumber,
            notification.Return.InvoiceId,
            Status = notification.Return.Status.ToString(),
            ReturnType = notification.Return.ReturnType.ToString(),
            notification.RefundAmount,
            notification.Return.RestockingFee,
            notification.Return.CurrencyCode,
            notification.Return.RefundAmountInStoreCurrency,
            notification.Return.RefundPaymentId,
            notification.Return.GiftCardId,
            notification.Return.ExchangeInvoiceId,
            notification.Return.DateCompleted
        }, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    public Task HandleAsync(ReturnStatusChangedNotification notification, CancellationToken ct)
        => DispatchForStoreAsync(Constants.WebhookTopics.ReturnStatusChanged, notification, new
        {
            notification.Return.Id,
            notification.Return.RmaNumber,
            notification.Return.InvoiceId,
            PreviousStatus = notification.OldStatus.ToString(),
            NewStatus = notification.NewStatus.ToString(),
            notification.Reason
        }, notification.Return.Id, "Return", notification.Return.StoreId ?? notification.Return.Invoice?.StoreId, ct);

    #endregion

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveEntityStoreScopeTargetAsync(Guid? entityStoreId, CancellationToken ct)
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

    private Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveProviderConfigurationStoreScopeTargetAsync(Guid? providerStoreId, CancellationToken ct)
    {
        if (providerStoreId.HasValue && providerStoreId.Value != Guid.Empty)
        {
            return ResolveEntityStoreScopeTargetAsync(providerStoreId, ct);
        }

        return ResolveAmbientOrDefaultStoreScopeTargetAsync(ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveOrderStoreScopeTargetAsync(
        Accounting.Models.Order order,
        CancellationToken ct,
        Guid? fallbackStoreId = null)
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

        if ((!entityStoreId.HasValue || entityStoreId.Value == Guid.Empty) &&
            fallbackStoreId.HasValue && fallbackStoreId.Value != Guid.Empty)
        {
            entityStoreId = fallbackStoreId;
        }

        return await ResolveEntityStoreScopeTargetAsync(entityStoreId, ct);
    }

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolvePaymentStoreScopeTargetAsync(Accounting.Models.Payment payment, CancellationToken ct)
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

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveShipmentStoreScopeTargetAsync(Shipping.Models.Shipment shipment, CancellationToken ct)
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

    private async Task<(Guid StoreId, string? StoreKey, bool IsDefault)?> ResolveAbandonedCheckoutStoreScopeTargetAsync(Guid abandonedCheckoutId, CancellationToken ct)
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

    private async Task<string?> ResolveStoreCurrencyCodeAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            try
            {
                return (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.StoreCurrencyCode;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to resolve runtime store currency for webhook payload; falling back to appsettings.");
            }
        }

        return merchelloSettings?.Value.StoreCurrencyCode;
    }

    private Task DispatchForStoreAsync<T>(
        string topic,
        MerchelloNotification notification,
        T payload,
        Guid entityId,
        string entityType,
        Guid? entityStoreId,
        CancellationToken ct) where T : class
        => DispatchScopedAsync(topic, notification, payload, entityId, entityType, token => ResolveEntityStoreScopeTargetAsync(entityStoreId, token), ct);

    private Task DispatchAmbientAsync<T>(
        string topic,
        MerchelloNotification notification,
        T payload,
        Guid entityId,
        string entityType,
        CancellationToken ct) where T : class
        => DispatchScopedAsync(topic, notification, payload, entityId, entityType, ResolveAmbientOrDefaultStoreScopeTargetAsync, ct);

    private async Task DispatchScopedAsync<T>(
        string topic,
        MerchelloNotification notification,
        T payload,
        Guid entityId,
        string entityType,
        Func<CancellationToken, Task<(Guid StoreId, string? StoreKey, bool IsDefault)?>> resolveStoreScopeTargetAsync,
        CancellationToken ct) where T : class
    {
        try
        {
            var storeScopeTarget = await resolveStoreScopeTargetAsync(ct);
            using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
            await DispatchCoreAsync(topic, notification, payload, entityId, entityType, ct);
        }
        catch (Exception ex)
        {
            // Never let webhook failures break the main operation
            logger.LogError(ex, "Failed to dispatch webhook for {Topic}", topic);
        }
    }

    private async Task DispatchInActiveScopeAsync<T>(
        string topic,
        MerchelloNotification notification,
        T payload,
        Guid entityId,
        string entityType,
        CancellationToken ct) where T : class
    {
        try
        {
            await DispatchCoreAsync(topic, notification, payload, entityId, entityType, ct);
        }
        catch (Exception ex)
        {
            // Never let webhook failures break the main operation
            logger.LogError(ex, "Failed to dispatch webhook for {Topic}", topic);
        }
    }

    private async Task DispatchCoreAsync<T>(
        string topic,
        MerchelloNotification notification,
        T payload,
        Guid entityId,
        string entityType,
        CancellationToken ct) where T : class
    {
        var deliveryId = await webhookService.QueueDeliveryAsync(topic, payload, entityId, entityType, ct);
        if (deliveryId != Guid.Empty)
        {
            var queuedCount = notification.State.TryGetValue(WebhooksQueuedStateKey, out var existingObj) && existingObj is int existingCount
                ? existingCount
                : 0;
            notification.State[WebhooksQueuedStateKey] = queuedCount + 1;
            notification.State[LastWebhookDeliveryIdStateKey] = deliveryId;
        }
    }
}
