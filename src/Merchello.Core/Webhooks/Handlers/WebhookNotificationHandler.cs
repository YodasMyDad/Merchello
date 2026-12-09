using Merchello.Core.DigitalProducts.Notifications;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Notifications;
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
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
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
    IOptions<WebhookSettings> options,
    ILogger<WebhookNotificationHandler> logger,
    IPaymentService? paymentService = null,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null)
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
      INotificationAsyncHandler<SubscriptionCancelledNotification>,
      INotificationAsyncHandler<SubscriptionPausedNotification>,
      INotificationAsyncHandler<SubscriptionResumedNotification>,
      INotificationAsyncHandler<SubscriptionEndedNotification>
{
    private readonly WebhookSettings _settings = options.Value;

    #region Orders

    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.OrderCreated, new
        {
            notification.Order.Id,
            notification.Order.InvoiceId,
            notification.Order.Status,
            notification.Order.DateCreated
        }, notification.Order.Id, "Order", ct);

    public Task HandleAsync(OrderSavedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.OrderUpdated, new
        {
            notification.Order.Id,
            notification.Order.InvoiceId,
            notification.Order.Status,
            notification.Order.DateUpdated
        }, notification.Order.Id, "Order", ct);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.OrderStatusChanged, new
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
        }, notification.Order.Id, "Order", ct);

    public async Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken ct)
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

        await DispatchAsync(Constants.WebhookTopics.OrderCustomStatusChanged, payload, notification.Order.Id, "Order", ct);

        var customTopic = notification.NewStatus?.TriggerWebhookTopic;
        if (!string.IsNullOrWhiteSpace(customTopic) &&
            !string.Equals(customTopic, Constants.WebhookTopics.OrderCustomStatusChanged, StringComparison.OrdinalIgnoreCase))
        {
            await DispatchAsync(customTopic, payload, notification.Order.Id, "Order", ct);
        }
    }

    #endregion

    #region Invoices

    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.InvoiceCreated, new
        {
            notification.Invoice.Id,
            notification.Invoice.InvoiceNumber,
            notification.Invoice.CurrencyCode,
            notification.Invoice.StoreCurrencyCode,
            notification.Invoice.Total,
            notification.Invoice.TotalInStoreCurrency,
            notification.Invoice.PricingExchangeRate,
            notification.Invoice.DateCreated
        }, notification.Invoice.Id, "Invoice", ct);

    public Task HandleAsync(InvoiceDeletedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.InvoiceDeleted, new
        {
            notification.Invoice.Id,
            notification.Invoice.InvoiceNumber
        }, notification.Invoice.Id, "Invoice", ct);

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.OrderCancelled, new
        {
            notification.Invoice.Id,
            notification.Invoice.InvoiceNumber,
            notification.Reason
        }, notification.Invoice.Id, "Invoice", ct);

    #endregion

    #region Payments

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => HandlePaymentSettledWebhookAsync(notification.Payment, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => HandlePaymentSettledWebhookAsync(notification.Payment, ct);

    private async Task HandlePaymentSettledWebhookAsync(Accounting.Models.Payment payment, CancellationToken ct)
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

        await DispatchAsync(Constants.WebhookTopics.InvoicePaid, new
        {
            payment.Id,
            payment.InvoiceId,
            payment.Amount,
            payment.CurrencyCode,
            payment.AmountInStoreCurrency,
            payment.PaymentSuccess,
            payment.PaymentProviderAlias
        }, payment.InvoiceId, "Payment", ct);
    }

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.InvoiceRefunded, new
        {
            notification.RefundPayment.Id,
            notification.RefundPayment.InvoiceId,
            notification.RefundAmount,
            notification.RefundPayment.CurrencyCode,
            notification.RefundPayment.AmountInStoreCurrency,
            notification.RefundReason
        }, notification.RefundPayment.InvoiceId, "Payment", ct);

    #endregion

    #region Products

    public Task HandleAsync(ProductCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.ProductCreated, new
        {
            notification.Product.Id,
            Name = notification.Product.RootName
        }, notification.Product.Id, "ProductRoot", ct);

    public Task HandleAsync(ProductSavedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.ProductUpdated, new
        {
            notification.Product.Id,
            Name = notification.Product.RootName
        }, notification.Product.Id, "ProductRoot", ct);

    public Task HandleAsync(ProductDeletedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.ProductDeleted, new
        {
            Id = notification.ProductId,
            Name = notification.ProductName
        }, notification.ProductId, "ProductRoot", ct);

    #endregion

    #region Customers

    public Task HandleAsync(CustomerCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CustomerCreated, new
        {
            notification.Customer.Id,
            notification.Customer.Email,
            notification.Customer.FirstName,
            notification.Customer.LastName,
            notification.Customer.DateCreated
        }, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerSavedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CustomerUpdated, new
        {
            notification.Customer.Id,
            notification.Customer.Email,
            notification.Customer.FirstName,
            notification.Customer.LastName,
            notification.Customer.DateUpdated
        }, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomerDeletedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CustomerDeleted, new
        {
            notification.Customer.Id,
            notification.Customer.Email
        }, notification.Customer.Id, "Customer", ct);

    public Task HandleAsync(CustomersMergedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CustomerMerged, new
        {
            notification.SourceCustomerId,
            TargetCustomerId = notification.TargetCustomer.Id,
            notification.Result.InvoicesTransferred,
            notification.Result.MergedAtUtc
        }, notification.TargetCustomer.Id, "Customer", ct);

    public Task HandleAsync(CustomerErasedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CustomerErased, new
        {
            notification.CustomerId,
            notification.AnonymizedAtUtc,
            notification.LinkedMemberDeleted,
            notification.InvoicesPreservedAndScrubbed
        }, notification.CustomerId, "Customer", ct);

    #endregion

    #region Shipments

    public Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.ShipmentCreated, new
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
        }, notification.Shipment.Id, "Shipment", ct);

    public Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.ShipmentUpdated, new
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
        }, notification.Shipment.Id, "Shipment", ct);

    public Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.ShipmentStatusChanged, new
        {
            notification.Shipment.Id,
            notification.Shipment.OrderId,
            PreviousStatus = notification.OldStatus.ToString(),
            NewStatus = notification.NewStatus.ToString(),
            Status = notification.Shipment.Status.ToString(),
            notification.Shipment.Carrier,
            notification.Shipment.TrackingNumber,
            notification.Shipment.TrackingUrl,
            notification.Shipment.ShippedDate,
            notification.Shipment.ActualDeliveryDate
        }, notification.Shipment.Id, "Shipment", ct);

    #endregion

    #region Discounts

    public Task HandleAsync(DiscountCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DiscountCreated, new
        {
            notification.Discount.Id,
            notification.Discount.Name,
            notification.Discount.Code,
            notification.Discount.Category,
            notification.Discount.Status
        }, notification.Discount.Id, "Discount", ct);

    public Task HandleAsync(DiscountSavedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DiscountUpdated, new
        {
            notification.Discount.Id,
            notification.Discount.Name,
            notification.Discount.Code,
            notification.Discount.Category,
            notification.Discount.Status
        }, notification.Discount.Id, "Discount", ct);

    public Task HandleAsync(DiscountDeletedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DiscountDeleted, new
        {
            notification.Discount.Id,
            notification.Discount.Name,
            notification.Discount.Code
        }, notification.Discount.Id, "Discount", ct);

    #endregion

    #region Inventory

    public Task HandleAsync(StockAdjustedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.InventoryAdjusted, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.PreviousStock,
            notification.NewStock,
            notification.Reason
        }, notification.ProductId, "Product", ct);

    public Task HandleAsync(LowStockNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.InventoryLowStock, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.CurrentStock,
            notification.Threshold
        }, notification.ProductId, "Product", ct);

    public Task HandleAsync(StockReservedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.InventoryReserved, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.Quantity,
            notification.RemainingAvailable
        }, notification.ProductId, "Product", ct);

    public Task HandleAsync(StockAllocatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.InventoryAllocated, new
        {
            notification.ProductId,
            notification.WarehouseId,
            notification.Quantity,
            notification.RemainingStock
        }, notification.ProductId, "Product", ct);

    #endregion

    #region Baskets

    public Task HandleAsync(BasketCreatedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketCreated, storeCurrencyCode => new
        {
            notification.Basket.Id,
            notification.Basket.CustomerId,
            notification.Basket.Currency,
            DisplayCurrencyCode = notification.Basket.Currency,
            StoreCurrencyCode = storeCurrencyCode,
            notification.Basket.SubTotal,
            notification.Basket.Total,
            notification.Basket.DateCreated
        }, notification.Basket.Id, "Basket", ct);

    public Task HandleAsync(BasketItemAddedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, storeCurrencyCode => new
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
        }, notification.Basket.Id, "Basket", ct);

    public Task HandleAsync(BasketItemRemovedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, storeCurrencyCode => new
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
        }, notification.Basket.Id, "Basket", ct);

    public Task HandleAsync(BasketItemQuantityChangedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, storeCurrencyCode => new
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
        }, notification.Basket.Id, "Basket", ct);

    private async Task DispatchWithStoreCurrencyAsync<T>(
        string topic,
        Func<string?, T> payloadFactory,
        Guid entityId,
        string entityType,
        CancellationToken ct) where T : class
    {
        try
        {
            var storeCurrencyCode = await ResolveStoreCurrencyCodeAsync(ct);
            await DispatchAsync(topic, payloadFactory(storeCurrencyCode), entityId, entityType, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to dispatch webhook for topic {Topic}, entity {EntityId}", topic, entityId);
        }
    }

    public Task HandleAsync(BasketClearedNotification notification, CancellationToken ct)
        => DispatchWithStoreCurrencyAsync(Constants.WebhookTopics.BasketUpdated, storeCurrencyCode => new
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
        }, notification.Basket.Id, "Basket", ct);

    #endregion

    #region Checkout

    public Task HandleAsync(CheckoutAbandonedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CheckoutAbandoned, new
        {
            notification.AbandonedCheckoutId,
            notification.BasketId,
            notification.CustomerEmail,
            notification.CustomerName,
            notification.BasketTotal,
            notification.CurrencyCode
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutAbandonedFirstNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CheckoutAbandonedFirst, new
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
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutAbandonedReminderNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CheckoutAbandonedReminder, new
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
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutAbandonedFinalNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CheckoutAbandonedFinal, new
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
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutRecoveredNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CheckoutRecovered, new
        {
            notification.AbandonedCheckoutId,
            notification.BasketId,
            notification.CustomerEmail,
            notification.BasketTotal,
            notification.CurrencyCode,
            notification.OriginalAbandonmentDate
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    public Task HandleAsync(CheckoutRecoveryConvertedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.CheckoutConverted, new
        {
            notification.AbandonedCheckoutId,
            notification.InvoiceId,
            notification.CustomerEmail,
            notification.OrderTotal,
            notification.CurrencyCode,
            notification.OriginalAbandonmentDate,
            notification.RecoveredDate
        }, notification.AbandonedCheckoutId, "AbandonedCheckout", ct);

    #endregion

    #region Digital Products

    public Task HandleAsync(DigitalProductDeliveredNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DigitalDelivered, new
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
        }, notification.Invoice.Id, "Invoice", ct);

    #endregion

    #region Fulfilment

    public Task HandleAsync(FulfilmentSubmittedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.FulfilmentSubmitted, new
        {
            OrderId = notification.Order.Id,
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            ProviderReference = notification.ProviderReference,
            SubmittedAt = notification.Order.FulfilmentSubmittedAt
        }, notification.Order.Id, "Order", ct);

    public Task HandleAsync(FulfilmentSubmissionFailedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.FulfilmentFailed, new
        {
            OrderId = notification.Order.Id,
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            notification.ErrorMessage,
            notification.RetryCount
        }, notification.Order.Id, "Order", ct);

    public Task HandleAsync(FulfilmentInventoryUpdatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.FulfilmentInventoryUpdated, new
        {
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            notification.SyncLog.ItemsProcessed,
            notification.SyncLog.ItemsSucceeded,
            notification.SyncLog.ItemsFailed,
            notification.SyncLog.CompletedAt
        }, notification.ProviderConfiguration.Id, "FulfilmentProviderConfiguration", ct);

    public Task HandleAsync(FulfilmentProductSyncedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.FulfilmentProductSynced, new
        {
            ProviderKey = notification.ProviderConfiguration.ProviderKey,
            notification.SyncLog.ItemsProcessed,
            notification.SyncLog.ItemsSucceeded,
            notification.SyncLog.ItemsFailed,
            notification.SyncLog.CompletedAt
        }, notification.ProviderConfiguration.Id, "FulfilmentProviderConfiguration", ct);

    #endregion

    #region Gift Cards

    public Task HandleAsync(GiftCardCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.GiftCardCreated, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.GiftCard.InitialBalance,
            notification.GiftCard.CurrentBalance,
            notification.GiftCard.CurrencyCode,
            Status = notification.GiftCard.Status.ToString(),
            notification.GiftCard.DateCreated
        }, notification.GiftCard.Id, "GiftCard", ct);

    public Task HandleAsync(GiftCardActivatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.GiftCardActivated, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.GiftCard.CurrentBalance,
            notification.GiftCard.CurrencyCode,
            Status = notification.GiftCard.Status.ToString()
        }, notification.GiftCard.Id, "GiftCard", ct);

    public Task HandleAsync(GiftCardRedeemedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.GiftCardRedeemed, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.Transaction.Amount,
            notification.Transaction.BalanceAfter,
            notification.GiftCard.CurrencyCode,
            notification.Transaction.InvoiceId,
            notification.Transaction.DateCreated
        }, notification.GiftCard.Id, "GiftCard", ct);

    public Task HandleAsync(GiftCardReloadedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.GiftCardReloaded, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.Transaction.Amount,
            notification.Transaction.BalanceAfter,
            notification.GiftCard.CurrencyCode,
            notification.Transaction.DateCreated
        }, notification.GiftCard.Id, "GiftCard", ct);

    public Task HandleAsync(GiftCardExpiredNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.GiftCardExpired, new
        {
            notification.GiftCard.Id,
            MaskedCode = MaskGiftCardCode(notification.GiftCard.Code),
            notification.ExpiredBalance,
            notification.GiftCard.CurrencyCode
        }, notification.GiftCard.Id, "GiftCard", ct);

    private static string MaskGiftCardCode(string code) =>
        code.Length <= 4 ? "****" : $"****-{code[^4..]}";

    #endregion

    #region Draft Orders

    public Task HandleAsync(DraftOrderCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DraftOrderCreated, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            Status = notification.DraftOrder.Status.ToString(),
            notification.DraftOrder.Total,
            notification.DraftOrder.CurrencyCode,
            notification.DraftOrder.DateCreated
        }, notification.DraftOrder.Id, "DraftOrder", ct);

    public Task HandleAsync(DraftOrderLinkSentNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DraftOrderLinkSent, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            notification.PaymentLinkUrl,
            notification.ExpiresAtUtc
        }, notification.DraftOrder.Id, "DraftOrder", ct);

    public Task HandleAsync(DraftOrderConvertedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DraftOrderConverted, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            notification.InvoiceId,
            notification.InvoiceNumber
        }, notification.DraftOrder.Id, "DraftOrder", ct);

    public Task HandleAsync(DraftOrderExpiredNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.DraftOrderExpired, new
        {
            notification.DraftOrder.Id,
            notification.DraftOrder.DraftNumber,
            Status = notification.DraftOrder.Status.ToString()
        }, notification.DraftOrder.Id, "DraftOrder", ct);

    #endregion

    #region Subscriptions

    public Task HandleAsync(SubscriptionCreatedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.SubscriptionCreated, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString(),
            notification.Subscription.Amount,
            notification.Subscription.CurrencyCode,
            notification.Subscription.CustomerId,
            notification.Subscription.DateCreated
        }, notification.Subscription.Id, "Subscription", ct);

    public Task HandleAsync(SubscriptionRenewedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.SubscriptionRenewed, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            InvoiceId = notification.RenewalInvoice?.Id,
            notification.Subscription.Amount,
            notification.Subscription.CurrencyCode,
            notification.Subscription.CurrentPeriodEnd
        }, notification.Subscription.Id, "Subscription", ct);

    public Task HandleAsync(SubscriptionPaymentFailedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.SubscriptionPaymentFailed, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString(),
            Reason = notification.FailureReason
        }, notification.Subscription.Id, "Subscription", ct);

    public Task HandleAsync(SubscriptionCancelledNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.SubscriptionCancelled, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString(),
            notification.Reason,
            notification.Subscription.CancelAtPeriodEnd
        }, notification.Subscription.Id, "Subscription", ct);

    public Task HandleAsync(SubscriptionPausedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.SubscriptionPaused, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString()
        }, notification.Subscription.Id, "Subscription", ct);

    public Task HandleAsync(SubscriptionResumedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.SubscriptionResumed, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString()
        }, notification.Subscription.Id, "Subscription", ct);

    public Task HandleAsync(SubscriptionEndedNotification notification, CancellationToken ct)
        => DispatchAsync(Constants.WebhookTopics.SubscriptionEnded, new
        {
            notification.Subscription.Id,
            notification.Subscription.PlanName,
            notification.Subscription.ProviderSubscriptionId,
            Status = notification.Subscription.Status.ToString()
        }, notification.Subscription.Id, "Subscription", ct);

    #endregion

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

    private async Task DispatchAsync<T>(
        string topic,
        T payload,
        Guid entityId,
        string entityType,
        CancellationToken ct) where T : class
    {
        try
        {
            await webhookService.QueueDeliveryAsync(topic, payload, entityId, entityType, ct);
        }
        catch (Exception ex)
        {
            // Never let webhook failures break the main operation
            logger.LogError(ex, "Failed to dispatch webhook for {Topic}", topic);
        }
    }
}
