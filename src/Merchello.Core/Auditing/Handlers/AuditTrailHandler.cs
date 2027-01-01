using System.Globalization;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Extensions;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Base;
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
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Auditing.Handlers;

/// <summary>
/// Domain-wide compliance audit trail notification handler running at priority 2000
/// (alongside timeline handlers, before email 2100 and webhooks 2200).
/// Fault-isolated: never throws or disrupts domain operations, skips during seed installation,
/// and intentionally omits MCP/GDPR/Merge/AccountActivation events that write their own compliance rows directly.
/// </summary>
[NotificationHandlerPriority(2000)]
public class AuditTrailHandler(
    IAuditTrailService auditTrailService,
    ILogger<AuditTrailHandler> logger,
    ISeedDataInstallationState? seedDataInstallationState = null,
    IStoreContext? storeContext = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null)
    : INotificationAsyncHandler<OrderCreatedNotification>,
      INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<OrderCustomStatusChangedNotification>,
      INotificationAsyncHandler<InvoiceSavedNotification>,
      INotificationAsyncHandler<InvoiceCancelledNotification>,
      INotificationAsyncHandler<InvoiceDeletedNotification>,
      INotificationAsyncHandler<PaymentCreatedNotification>,
      INotificationAsyncHandler<PaymentCapturedNotification>,
      INotificationAsyncHandler<PaymentVoidedNotification>,
      INotificationAsyncHandler<PaymentRefundedNotification>,
      INotificationAsyncHandler<PaymentRefundFailedNotification>,
      INotificationAsyncHandler<PaymentFailedNotification>,
      INotificationAsyncHandler<PaymentDisputeOpenedNotification>,
      INotificationAsyncHandler<PaymentDisputeResolvedNotification>,
      INotificationAsyncHandler<ReturnRequestedNotification>,
      INotificationAsyncHandler<ReturnRefundedNotification>,
      INotificationAsyncHandler<ReturnStatusChangedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentSavedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>,
      INotificationAsyncHandler<StockAdjustedNotification>,
      INotificationAsyncHandler<StockReservedNotification>,
      INotificationAsyncHandler<StockAllocatedNotification>,
      INotificationAsyncHandler<StockReleasedNotification>,
      INotificationAsyncHandler<ProductCreatedNotification>,
      INotificationAsyncHandler<ProductSavedNotification>,
      INotificationAsyncHandler<ProductDeletedNotification>,
      INotificationAsyncHandler<CustomerCreatedNotification>,
      INotificationAsyncHandler<CustomerSavedNotification>,
      INotificationAsyncHandler<CustomerDeletedNotification>,
      INotificationAsyncHandler<DiscountCreatedNotification>,
      INotificationAsyncHandler<DiscountSavedNotification>,
      INotificationAsyncHandler<DiscountDeletedNotification>,
      INotificationAsyncHandler<DiscountCodeAppliedNotification>,
      INotificationAsyncHandler<DiscountCodeRemovedNotification>,
      INotificationAsyncHandler<GiftCardCreatedNotification>,
      INotificationAsyncHandler<GiftCardActivatedNotification>,
      INotificationAsyncHandler<GiftCardRedeemedNotification>,
      INotificationAsyncHandler<GiftCardReloadedNotification>,
      INotificationAsyncHandler<GiftCardBalanceAdjustedNotification>,
      INotificationAsyncHandler<GiftCardSuspendedNotification>,
      INotificationAsyncHandler<GiftCardCancelledNotification>,
      INotificationAsyncHandler<DraftOrderCreatedNotification>,
      INotificationAsyncHandler<DraftOrderConvertedNotification>,
      INotificationAsyncHandler<DraftOrderExpiredNotification>,
      INotificationAsyncHandler<SubscriptionCreatedNotification>,
      INotificationAsyncHandler<SubscriptionPausedNotification>,
      INotificationAsyncHandler<SubscriptionResumedNotification>,
      INotificationAsyncHandler<SubscriptionCancelledNotification>,
      INotificationAsyncHandler<SubscriptionEndedNotification>,
      INotificationAsyncHandler<ReviewStatusChangedNotification>,
      INotificationAsyncHandler<ReviewDeletedNotification>
{
    internal const string AuditSuppressedStateKey = "MerchelloAuditSuppressed";

    #region Orders & Invoices

    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Order.StoreId ?? notification.Order.Invoice?.StoreId,
            EntityType = "Order",
            EntityId = notification.Order.Id,
            EntityReference = notification.Order.Invoice?.InvoiceNumber ?? ShortId(notification.Order.Id),
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Order.InvoiceId,
            Action = AuditAction.Created,
            ActionDescription = $"Order created with status {notification.Order.Status}.",
            ExtendedData = new Dictionary<string, object>
            {
                ["status"] = notification.Order.Status.ToString(),
                ["warehouseId"] = notification.Order.WarehouseId.ToString("D"),
                ["fulfillmentType"] = notification.Order.FulfillmentType.ToString()
            }
        }, ct);

    public Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Order.StoreId ?? notification.Order.Invoice?.StoreId,
            EntityType = "Order",
            EntityId = notification.Order.Id,
            EntityReference = notification.Order.Invoice?.InvoiceNumber ?? ShortId(notification.Order.Id),
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Order.InvoiceId,
            Action = AuditAction.StatusChanged,
            ActionDescription = string.IsNullOrWhiteSpace(notification.Reason)
                ? $"Order status changed from {notification.OldStatus} to {notification.NewStatus}."
                : $"Order status changed from {notification.OldStatus} to {notification.NewStatus}: {notification.Reason}",
            FieldName = "Status",
            OldValue = notification.OldStatus.ToString(),
            NewValue = notification.NewStatus.ToString(),
            Changes = [new FieldChange("Status", notification.OldStatus.ToString(), notification.NewStatus.ToString())]
        }, ct);

    public Task HandleAsync(OrderCustomStatusChangedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Order.StoreId ?? notification.Order.Invoice?.StoreId,
            EntityType = "Order",
            EntityId = notification.Order.Id,
            EntityReference = notification.Order.Invoice?.InvoiceNumber ?? ShortId(notification.Order.Id),
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Order.InvoiceId,
            Action = AuditAction.StatusChanged,
            ActionDescription = $"Order custom status changed from {notification.PreviousStatus?.Name ?? "None"} to {notification.NewStatus?.Name ?? "None"}.",
            FieldName = "CustomOrderStatus",
            OldValue = notification.PreviousStatus?.Name,
            NewValue = notification.NewStatus?.Name,
            Changes = [new FieldChange("CustomOrderStatus", notification.PreviousStatus?.Name, notification.NewStatus?.Name)]
        }, ct);

    public Task HandleAsync(InvoiceSavedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Invoice.StoreId,
            EntityType = "Invoice",
            EntityId = notification.Invoice.Id,
            EntityReference = notification.Invoice.InvoiceNumber,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Invoice.CustomerId,
            Action = AuditAction.Created,
            ActionDescription = $"Invoice {notification.Invoice.InvoiceNumber} saved ({notification.Invoice.Total.ToString("F2", CultureInfo.InvariantCulture)} {notification.Invoice.CurrencyCode}).",
            ExtendedData = new Dictionary<string, object>
            {
                ["currencyCode"] = notification.Invoice.CurrencyCode,
                ["total"] = notification.Invoice.Total,
                ["channel"] = notification.Invoice.Channel
            }
        }, ct);

    public Task HandleAsync(InvoiceCancelledNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Invoice.StoreId,
            EntityType = "Invoice",
            EntityId = notification.Invoice.Id,
            EntityReference = notification.Invoice.InvoiceNumber,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Invoice.CustomerId,
            Action = AuditAction.Cancelled,
            ActionDescription = string.IsNullOrWhiteSpace(notification.Reason)
                ? $"Invoice {notification.Invoice.InvoiceNumber} cancelled."
                : $"Invoice {notification.Invoice.InvoiceNumber} cancelled: {notification.Reason}",
            FieldName = "IsCancelled",
            OldValue = "false",
            NewValue = "true",
            Changes = [new FieldChange("IsCancelled", "false", "true")]
        }, ct);

    public Task HandleAsync(InvoiceDeletedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Invoice.StoreId,
            EntityType = "Invoice",
            EntityId = notification.Invoice.Id,
            EntityReference = notification.Invoice.InvoiceNumber,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Invoice.CustomerId,
            Action = AuditAction.Deleted,
            ActionDescription = $"Invoice {notification.Invoice.InvoiceNumber} deleted."
        }, ct);

    #endregion

    #region Payments

    public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Payment.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.Payment.Id,
            EntityReference = notification.Payment.PaymentProviderAlias ?? notification.Payment.PaymentMethod ?? notification.Payment.TransactionId,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Payment.InvoiceId,
            Action = AuditAction.PaymentReceived,
            ActionDescription = $"Payment {notification.Payment.CaptureStatus} for {notification.Payment.Amount.ToString("F2", CultureInfo.InvariantCulture)} {notification.Payment.CurrencyCode} via {notification.Payment.PaymentProviderAlias ?? notification.Payment.PaymentMethod ?? "unknown"}.",
            ExtendedData = new Dictionary<string, object>
            {
                ["amount"] = notification.Payment.Amount,
                ["currencyCode"] = notification.Payment.CurrencyCode,
                ["captureStatus"] = notification.Payment.CaptureStatus.ToString(),
                ["providerAlias"] = notification.Payment.PaymentProviderAlias ?? string.Empty,
                ["transactionId"] = notification.Payment.TransactionId ?? string.Empty
            }
        }, ct);

    public Task HandleAsync(PaymentCapturedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Payment.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.Payment.Id,
            EntityReference = notification.Payment.PaymentProviderAlias ?? notification.Payment.PaymentMethod ?? notification.Payment.TransactionId,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Payment.InvoiceId,
            Action = AuditAction.PaymentReceived,
            ActionDescription = $"Captured {notification.CapturedAmount.ToString("F2", CultureInfo.InvariantCulture)} {notification.Payment.CurrencyCode} via {notification.Payment.PaymentProviderAlias ?? notification.Payment.PaymentMethod ?? "unknown"}.",
            FieldName = "CaptureStatus",
            OldValue = "Authorized",
            NewValue = "Captured",
            Changes = [new FieldChange("CaptureStatus", "Authorized", "Captured")]
        }, ct);

    public Task HandleAsync(PaymentVoidedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Payment.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.Payment.Id,
            EntityReference = notification.Payment.PaymentProviderAlias ?? notification.Payment.PaymentMethod ?? notification.Payment.TransactionId,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Payment.InvoiceId,
            Action = AuditAction.Cancelled,
            ActionDescription = string.IsNullOrWhiteSpace(notification.Reason)
                ? "Payment authorization voided."
                : $"Payment authorization voided: {notification.Reason}",
            FieldName = "CaptureStatus",
            OldValue = notification.WasCaptured ? "Captured" : "Authorized",
            NewValue = "Voided",
            Changes = [new FieldChange("CaptureStatus", notification.WasCaptured ? "Captured" : "Authorized", "Voided")]
        }, ct);

    public Task HandleAsync(PaymentRefundFailedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.RefundPayment.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.RefundPayment.Id,
            EntityReference = notification.RefundPayment.PaymentProviderAlias ?? notification.RefundPayment.TransactionId,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.RefundPayment.InvoiceId,
            Action = AuditAction.Custom,
            ActionDescription = $"Refund of {notification.RefundAmount.ToString("F2", CultureInfo.InvariantCulture)} {notification.RefundPayment.CurrencyCode} failed: {notification.Reason ?? "no reason given"}.",
            FieldName = "PaymentSuccess",
            OldValue = "True",
            NewValue = "False",
            Changes = [new FieldChange("PaymentSuccess", "True", "False")]
        }, ct);

    public Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.RefundPayment.Invoice?.StoreId ?? notification.OriginalPayment?.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.RefundPayment.Id,
            EntityReference = notification.RefundPayment.PaymentProviderAlias ?? notification.RefundPayment.PaymentMethod ?? notification.RefundPayment.TransactionId,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.RefundPayment.InvoiceId,
            Action = AuditAction.PaymentRefunded,
            ActionDescription = string.IsNullOrWhiteSpace(notification.RefundReason)
                ? $"Refunded {notification.RefundAmount.ToString("F2", CultureInfo.InvariantCulture)} {notification.RefundPayment.CurrencyCode}."
                : $"Refunded {notification.RefundAmount.ToString("F2", CultureInfo.InvariantCulture)} {notification.RefundPayment.CurrencyCode}: {notification.RefundReason}",
            ExtendedData = new Dictionary<string, object>
            {
                ["refundAmount"] = notification.RefundAmount,
                ["currencyCode"] = notification.RefundPayment.CurrencyCode,
                ["parentPaymentId"] = (notification.OriginalPayment?.Id ?? notification.RefundPayment.ParentPaymentId)?.ToString("D") ?? string.Empty
            }
        }, ct);

    public Task HandleAsync(PaymentFailedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.InvoiceId ?? Guid.Empty,
            EntityReference = notification.ProviderAlias,
            ParentEntityType = notification.InvoiceId.HasValue ? "Invoice" : null,
            ParentEntityId = notification.InvoiceId,
            Action = AuditAction.Custom,
            ActionDescription = string.IsNullOrWhiteSpace(notification.Reason)
                ? $"Payment {(notification.IsCancelled ? "cancelled" : "failed")} via {notification.ProviderAlias}."
                : $"Payment {(notification.IsCancelled ? "cancelled" : "failed")} via {notification.ProviderAlias}: {notification.Reason}"
        }, ct);

    public Task HandleAsync(PaymentDisputeOpenedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Payment.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.Payment.Id,
            EntityReference = notification.DisputeId,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Payment.InvoiceId,
            Action = AuditAction.StatusChanged,
            ActionDescription = string.IsNullOrWhiteSpace(notification.Reason)
                ? $"Payment dispute {notification.DisputeId} opened."
                : $"Payment dispute {notification.DisputeId} opened: {notification.Reason}",
            FieldName = "DisputeStatus",
            NewValue = "open",
            Changes = [new FieldChange("DisputeStatus", null, "open")]
        }, ct);

    public Task HandleAsync(PaymentDisputeResolvedNotification notification, CancellationToken ct)
    {
        var oldStatus = string.IsNullOrWhiteSpace(notification.PreviousStatus) ? "open" : notification.PreviousStatus;
        var newStatus = notification.Outcome ?? "closed";
        return LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Payment.Invoice?.StoreId,
            EntityType = "Payment",
            EntityId = notification.Payment.Id,
            EntityReference = notification.DisputeId,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Payment.InvoiceId,
            Action = AuditAction.StatusChanged,
            ActionDescription = $"Payment dispute {notification.DisputeId} resolved ({newStatus}).",
            FieldName = "DisputeStatus",
            OldValue = oldStatus,
            NewValue = newStatus,
            Changes = [new FieldChange("DisputeStatus", oldStatus, newStatus)]
        }, ct);
    }

    #endregion

    #region Returns (RMA)

    public Task HandleAsync(ReturnRequestedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Return.StoreId ?? notification.Return.Invoice?.StoreId,
            EntityType = "Return",
            EntityId = notification.Return.Id,
            EntityReference = notification.Return.RmaNumber,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Return.InvoiceId,
            Action = AuditAction.Created,
            ActionDescription = $"Return {notification.Return.RmaNumber} requested ({notification.Return.ReturnType})."
        }, ct);

    public Task HandleAsync(ReturnRefundedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Return.StoreId ?? notification.Return.Invoice?.StoreId,
            EntityType = "Return",
            EntityId = notification.Return.Id,
            EntityReference = notification.Return.RmaNumber,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Return.InvoiceId,
            Action = AuditAction.PaymentRefunded,
            ActionDescription = $"Return {notification.Return.RmaNumber} settled ({notification.RefundAmount.ToString("F2", CultureInfo.InvariantCulture)} {notification.Return.CurrencyCode})."
        }, ct);

    public Task HandleAsync(ReturnStatusChangedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Return.StoreId ?? notification.Return.Invoice?.StoreId,
            EntityType = "Return",
            EntityId = notification.Return.Id,
            EntityReference = notification.Return.RmaNumber,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.Return.InvoiceId,
            Action = notification.NewStatus == Returns.Models.ReturnStatus.Rejected || notification.NewStatus == Returns.Models.ReturnStatus.Cancelled
                ? AuditAction.Cancelled
                : AuditAction.StatusChanged,
            ActionDescription = string.IsNullOrWhiteSpace(notification.Reason)
                ? $"Return {notification.Return.RmaNumber} status changed from {notification.OldStatus} to {notification.NewStatus}."
                : $"Return {notification.Return.RmaNumber} status changed from {notification.OldStatus} to {notification.NewStatus}: {notification.Reason}",
            FieldName = "Status",
            OldValue = notification.OldStatus.ToString(),
            NewValue = notification.NewStatus.ToString(),
            Changes = [new FieldChange("Status", notification.OldStatus.ToString(), notification.NewStatus.ToString())]
        }, ct);

    #endregion

    #region Shipments & Inventory

    public Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Shipment.Order?.StoreId ?? notification.Shipment.Order?.Invoice?.StoreId,
            EntityType = "Shipment",
            EntityId = notification.Shipment.Id,
            EntityReference = notification.Shipment.TrackingNumber ?? notification.Shipment.Carrier ?? ShortId(notification.Shipment.Id),
            ParentEntityType = "Order",
            ParentEntityId = notification.Shipment.OrderId,
            Action = AuditAction.ShipmentCreated,
            ActionDescription = $"Shipment created ({notification.Shipment.Status}, {notification.Shipment.Carrier ?? notification.Shipment.ShipmentType.ToString()})."
        }, ct);

    public Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Shipment.Order?.StoreId ?? notification.Shipment.Order?.Invoice?.StoreId,
            EntityType = "Shipment",
            EntityId = notification.Shipment.Id,
            EntityReference = notification.Shipment.TrackingNumber ?? notification.Shipment.Carrier ?? ShortId(notification.Shipment.Id),
            ParentEntityType = "Order",
            ParentEntityId = notification.Shipment.OrderId,
            Action = AuditAction.ShipmentUpdated,
            ActionDescription = $"Shipment updated (Status: {notification.Shipment.Status}, Tracking: {notification.Shipment.TrackingNumber ?? "none"})."
        }, ct);

    public Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Shipment.Order?.StoreId ?? notification.Shipment.Order?.Invoice?.StoreId,
            EntityType = "Shipment",
            EntityId = notification.Shipment.Id,
            EntityReference = notification.Shipment.TrackingNumber ?? notification.Shipment.Carrier ?? ShortId(notification.Shipment.Id),
            ParentEntityType = "Order",
            ParentEntityId = notification.Shipment.OrderId,
            Action = notification.NewStatus switch
            {
                Shipping.Models.ShipmentStatus.Shipped => AuditAction.Shipped,
                Shipping.Models.ShipmentStatus.Delivered or Shipping.Models.ShipmentStatus.PickedUp => AuditAction.Delivered,
                Shipping.Models.ShipmentStatus.Cancelled => AuditAction.Cancelled,
                _ => AuditAction.StatusChanged
            },
            ActionDescription = $"Shipment status changed from {notification.OldStatus} to {notification.NewStatus}.",
            FieldName = "Status",
            OldValue = notification.OldStatus.ToString(),
            NewValue = notification.NewStatus.ToString(),
            Changes = [new FieldChange("Status", notification.OldStatus.ToString(), notification.NewStatus.ToString())]
        }, ct);

    public Task HandleAsync(StockAdjustedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "Product",
            EntityId = notification.ProductId,
            ParentEntityType = "Warehouse",
            ParentEntityId = notification.WarehouseId,
            Action = AuditAction.StockAdjusted,
            ActionDescription = string.IsNullOrWhiteSpace(notification.Reason)
                ? $"Stock adjusted from {notification.PreviousStock} to {notification.NewStock}."
                : $"Stock adjusted from {notification.PreviousStock} to {notification.NewStock}: {notification.Reason}",
            FieldName = "Stock",
            OldValue = notification.PreviousStock.ToString(CultureInfo.InvariantCulture),
            NewValue = notification.NewStock.ToString(CultureInfo.InvariantCulture),
            Changes = [new FieldChange("Stock", notification.PreviousStock.ToString(CultureInfo.InvariantCulture), notification.NewStock.ToString(CultureInfo.InvariantCulture))]
        }, ct);

    public Task HandleAsync(StockReservedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "Product",
            EntityId = notification.ProductId,
            ParentEntityType = "Warehouse",
            ParentEntityId = notification.WarehouseId,
            Action = AuditAction.StockReserved,
            ActionDescription = $"Reserved {notification.Quantity} unit(s); {notification.RemainingAvailable} remaining available."
        }, ct);

    public Task HandleAsync(StockAllocatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "Product",
            EntityId = notification.ProductId,
            ParentEntityType = "Warehouse",
            ParentEntityId = notification.WarehouseId,
            Action = AuditAction.StockAllocated,
            ActionDescription = $"Allocated {notification.Quantity} unit(s); {notification.RemainingStock} remaining in stock."
        }, ct);

    public Task HandleAsync(StockReleasedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "Product",
            EntityId = notification.ProductId,
            ParentEntityType = "Warehouse",
            ParentEntityId = notification.WarehouseId,
            Action = AuditAction.StockReleased,
            ActionDescription = $"Released {notification.Quantity} reserved unit(s)."
        }, ct);

    #endregion

    #region Catalog, Customers & Discounts

    public Task HandleAsync(ProductCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "ProductRoot",
            EntityId = notification.Product.Id,
            EntityReference = notification.Product.RootName,
            Action = AuditAction.Created,
            ActionDescription = $"Product '{notification.Product.RootName}' created (Status: {notification.Product.Status})."
        }, ct);

    public Task HandleAsync(ProductSavedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "ProductRoot",
            EntityId = notification.Product.Id,
            EntityReference = notification.Product.RootName,
            Action = AuditAction.Updated,
            ActionDescription = $"Product '{notification.Product.RootName}' saved (Status: {notification.Product.Status})."
        }, ct);

    public Task HandleAsync(ProductDeletedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "ProductRoot",
            EntityId = notification.ProductId,
            EntityReference = notification.ProductName,
            Action = AuditAction.Deleted,
            ActionDescription = $"Product '{notification.ProductName}' deleted."
        }, ct);

    public Task HandleAsync(CustomerCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "Customer",
            EntityId = notification.Customer.Id,
            EntityReference = notification.Customer.Email,
            Action = AuditAction.Created,
            ActionDescription = $"Customer '{notification.Customer.Email}' created."
        }, ct);

    public Task HandleAsync(CustomerSavedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "Customer",
            EntityId = notification.Customer.Id,
            EntityReference = notification.Customer.Email,
            Action = AuditAction.Updated,
            ActionDescription = $"Customer '{notification.Customer.Email}' updated."
        }, ct);

    public Task HandleAsync(CustomerDeletedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            EntityType = "Customer",
            EntityId = notification.Customer.Id,
            EntityReference = $"deleted-{notification.Customer.Id:N}@deleted.invalid",
            Action = AuditAction.Deleted,
            ActionDescription = "Customer permanently deleted."
        }, ct);

    public Task HandleAsync(DiscountCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Discount.StoreId,
            EntityType = "Discount",
            EntityId = notification.Discount.Id,
            EntityReference = notification.Discount.Code ?? notification.Discount.Name,
            Action = AuditAction.Created,
            ActionDescription = $"Discount '{notification.Discount.Name}' created ({notification.Discount.Status})."
        }, ct);

    public Task HandleAsync(DiscountSavedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Discount.StoreId,
            EntityType = "Discount",
            EntityId = notification.Discount.Id,
            EntityReference = notification.Discount.Code ?? notification.Discount.Name,
            Action = AuditAction.Updated,
            ActionDescription = $"Discount '{notification.Discount.Name}' updated ({notification.Discount.Status})."
        }, ct);

    public Task HandleAsync(DiscountDeletedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Discount.StoreId,
            EntityType = "Discount",
            EntityId = notification.Discount.Id,
            EntityReference = notification.Discount.Code ?? notification.Discount.Name,
            Action = AuditAction.Deleted,
            ActionDescription = $"Discount '{notification.Discount.Name}' deleted."
        }, ct);

    public Task HandleAsync(DiscountCodeAppliedNotification notification, CancellationToken ct)
    {
        var codeOrName = notification.Discount.Code ?? notification.Discount.Name;
        return LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Basket.StoreId,
            EntityType = "Basket",
            EntityId = notification.Basket.Id,
            EntityReference = codeOrName,
            ParentEntityType = notification.Basket.CustomerId.HasValue ? "Customer" : null,
            ParentEntityId = notification.Basket.CustomerId,
            Action = AuditAction.DiscountApplied,
            ActionDescription = $"Discount code '{codeOrName}' applied to basket."
        }, ct);
    }

    public Task HandleAsync(DiscountCodeRemovedNotification notification, CancellationToken ct)
    {
        var codeOrName = notification.Discount.Code ?? notification.Discount.Name;
        return LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Basket.StoreId,
            EntityType = "Basket",
            EntityId = notification.Basket.Id,
            EntityReference = codeOrName,
            ParentEntityType = notification.Basket.CustomerId.HasValue ? "Customer" : null,
            ParentEntityId = notification.Basket.CustomerId,
            Action = AuditAction.DiscountRemoved,
            ActionDescription = $"Discount code '{codeOrName}' removed from basket."
        }, ct);
    }

    #endregion

    #region Gift Cards, Draft Orders, Subscriptions & Reviews

    public Task HandleAsync(GiftCardCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.GiftCard.StoreId,
            EntityType = "GiftCard",
            EntityId = notification.GiftCard.Id,
            EntityReference = MaskCode(notification.GiftCard.Code),
            Action = AuditAction.Created,
            ActionDescription = $"Gift card {MaskCode(notification.GiftCard.Code)} created ({notification.GiftCard.InitialBalance.ToString("F2", CultureInfo.InvariantCulture)} {notification.GiftCard.CurrencyCode})."
        }, ct);

    public Task HandleAsync(GiftCardActivatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.GiftCard.StoreId,
            EntityType = "GiftCard",
            EntityId = notification.GiftCard.Id,
            EntityReference = MaskCode(notification.GiftCard.Code),
            Action = AuditAction.Activated,
            ActionDescription = $"Gift card {MaskCode(notification.GiftCard.Code)} activated."
        }, ct);

    public Task HandleAsync(GiftCardRedeemedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.GiftCard.StoreId,
            EntityType = "GiftCard",
            EntityId = notification.GiftCard.Id,
            EntityReference = MaskCode(notification.GiftCard.Code),
            ParentEntityType = notification.Transaction.InvoiceId.HasValue ? "Invoice" : null,
            ParentEntityId = notification.Transaction.InvoiceId,
            Action = AuditAction.Updated,
            ActionDescription = $"Gift card {MaskCode(notification.GiftCard.Code)} redeemed ({notification.Transaction.Amount.ToString("F2", CultureInfo.InvariantCulture)} {notification.GiftCard.CurrencyCode}; balance {notification.Transaction.BalanceAfter.ToString("F2", CultureInfo.InvariantCulture)})."
        }, ct);

    public Task HandleAsync(GiftCardReloadedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.GiftCard.StoreId,
            EntityType = "GiftCard",
            EntityId = notification.GiftCard.Id,
            EntityReference = MaskCode(notification.GiftCard.Code),
            Action = AuditAction.Updated,
            ActionDescription = $"Gift card {MaskCode(notification.GiftCard.Code)} reloaded (+{notification.Transaction.Amount.ToString("F2", CultureInfo.InvariantCulture)} {notification.GiftCard.CurrencyCode}; balance {notification.Transaction.BalanceAfter.ToString("F2", CultureInfo.InvariantCulture)})."
        }, ct);

    public Task HandleAsync(GiftCardBalanceAdjustedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.GiftCard.StoreId,
            EntityType = "GiftCard",
            EntityId = notification.GiftCard.Id,
            EntityReference = MaskCode(notification.GiftCard.Code),
            Action = AuditAction.Updated,
            ActionDescription = $"Gift card {MaskCode(notification.GiftCard.Code)} balance adjusted ({notification.Transaction.Amount.ToString("F2", CultureInfo.InvariantCulture)} {notification.GiftCard.CurrencyCode}; balance {notification.Transaction.BalanceAfter.ToString("F2", CultureInfo.InvariantCulture)})."
        }, ct);

    public Task HandleAsync(GiftCardSuspendedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.GiftCard.StoreId,
            EntityType = "GiftCard",
            EntityId = notification.GiftCard.Id,
            EntityReference = MaskCode(notification.GiftCard.Code),
            Action = AuditAction.Deactivated,
            ActionDescription = $"Gift card {MaskCode(notification.GiftCard.Code)} suspended."
        }, ct);

    public Task HandleAsync(GiftCardCancelledNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.GiftCard.StoreId,
            EntityType = "GiftCard",
            EntityId = notification.GiftCard.Id,
            EntityReference = MaskCode(notification.GiftCard.Code),
            Action = AuditAction.Cancelled,
            ActionDescription = $"Gift card {MaskCode(notification.GiftCard.Code)} cancelled."
        }, ct);

    public Task HandleAsync(DraftOrderCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.DraftOrder.StoreId,
            EntityType = "DraftOrder",
            EntityId = notification.DraftOrder.Id,
            EntityReference = notification.DraftOrder.DraftNumber,
            Action = AuditAction.Created,
            ActionDescription = $"Draft order {notification.DraftOrder.DraftNumber} created ({notification.DraftOrder.Total.ToString("F2", CultureInfo.InvariantCulture)} {notification.DraftOrder.CurrencyCode})."
        }, ct);

    public Task HandleAsync(DraftOrderConvertedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.DraftOrder.StoreId,
            EntityType = "DraftOrder",
            EntityId = notification.DraftOrder.Id,
            EntityReference = notification.DraftOrder.DraftNumber,
            ParentEntityType = "Invoice",
            ParentEntityId = notification.InvoiceId,
            Action = AuditAction.Completed,
            ActionDescription = $"Draft order {notification.DraftOrder.DraftNumber} converted to invoice {notification.InvoiceNumber}."
        }, ct);

    public Task HandleAsync(DraftOrderExpiredNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.DraftOrder.StoreId,
            EntityType = "DraftOrder",
            EntityId = notification.DraftOrder.Id,
            EntityReference = notification.DraftOrder.DraftNumber,
            Action = AuditAction.Deactivated,
            ActionDescription = $"Draft order {notification.DraftOrder.DraftNumber} expired."
        }, ct);

    public Task HandleAsync(SubscriptionCreatedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Subscription.StoreId,
            EntityType = "Subscription",
            EntityId = notification.Subscription.Id,
            EntityReference = notification.Subscription.PlanName,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Subscription.CustomerId,
            Action = AuditAction.Created,
            ActionDescription = $"Subscription '{notification.Subscription.PlanName}' created ({notification.Subscription.Amount.ToString("F2", CultureInfo.InvariantCulture)} {notification.Subscription.CurrencyCode})."
        }, ct);

    public Task HandleAsync(SubscriptionPausedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Subscription.StoreId,
            EntityType = "Subscription",
            EntityId = notification.Subscription.Id,
            EntityReference = notification.Subscription.PlanName,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Subscription.CustomerId,
            Action = AuditAction.Deactivated,
            ActionDescription = $"Subscription '{notification.Subscription.PlanName}' paused."
        }, ct);

    public Task HandleAsync(SubscriptionResumedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Subscription.StoreId,
            EntityType = "Subscription",
            EntityId = notification.Subscription.Id,
            EntityReference = notification.Subscription.PlanName,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Subscription.CustomerId,
            Action = AuditAction.Activated,
            ActionDescription = $"Subscription '{notification.Subscription.PlanName}' resumed."
        }, ct);

    public Task HandleAsync(SubscriptionCancelledNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Subscription.StoreId,
            EntityType = "Subscription",
            EntityId = notification.Subscription.Id,
            EntityReference = notification.Subscription.PlanName,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Subscription.CustomerId,
            Action = AuditAction.Cancelled,
            ActionDescription = $"Subscription '{notification.Subscription.PlanName}' cancelled" +
                (notification.IsOnlyInShop
                    ? $" in the shop only. Payment provider '{notification.Subscription.PaymentProviderAlias}' did not cancel it, and staff confirmed that they stopped it there themselves"
                    : string.Empty) +
                (string.IsNullOrWhiteSpace(notification.Reason) ? "." : $": {notification.Reason}")
        }, ct);

    public Task HandleAsync(SubscriptionEndedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Subscription.StoreId,
            EntityType = "Subscription",
            EntityId = notification.Subscription.Id,
            EntityReference = notification.Subscription.PlanName,
            ParentEntityType = "Customer",
            ParentEntityId = notification.Subscription.CustomerId,
            Action = AuditAction.Completed,
            ActionDescription = $"Subscription '{notification.Subscription.PlanName}' ended."
        }, ct);

    public Task HandleAsync(ReviewStatusChangedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.Review.StoreId,
            EntityType = "ProductReview",
            EntityId = notification.Review.Id,
            EntityReference = $"{notification.Review.Rating}★",
            ParentEntityType = "ProductRoot",
            ParentEntityId = notification.Review.ProductRootId,
            Action = notification.NewStatus == Reviews.Models.ReviewStatus.Approved
                ? AuditAction.Activated
                : AuditAction.StatusChanged,
            ActionDescription = $"Product review status changed from {notification.OldStatus} to {notification.NewStatus}.",
            FieldName = "Status",
            OldValue = notification.OldStatus.ToString(),
            NewValue = notification.NewStatus.ToString(),
            Changes = [new FieldChange("Status", notification.OldStatus.ToString(), notification.NewStatus.ToString())]
        }, ct);

    public Task HandleAsync(ReviewDeletedNotification notification, CancellationToken ct)
        => LogSafelyAsync(notification, new LogAuditEntryParameters
        {
            StoreId = notification.StoreId,
            EntityType = "ProductReview",
            EntityId = notification.ReviewId,
            ParentEntityType = "ProductRoot",
            ParentEntityId = notification.ProductRootId,
            Action = AuditAction.Deleted,
            ActionDescription = $"Product review deleted (previous status: {notification.PreviousStatus})."
        }, ct);

    #endregion

    private async Task LogSafelyAsync(
        MerchelloNotification notification,
        LogAuditEntryParameters parameters,
        CancellationToken ct)
    {
        try
        {
            if (seedDataInstallationState?.IsInstalling == true)
            {
                return;
            }

            if (notification.State.TryGetValue(AuditSuppressedStateKey, out var suppressed) &&
                suppressed is true)
            {
                return;
            }

            if (RepeatedNotifications.IsRunning &&
                efCoreScopeProvider != null &&
                parameters.EntityId != Guid.Empty)
            {
                using var dedupScope = efCoreScopeProvider.CreateScope();
                var alreadyLogged = await dedupScope.ExecuteWithContextAsync(async db =>
                    await db.AuditTrailEntries
                        .AsNoTracking()
                        .AnyAsync(e => e.EntityType == parameters.EntityType &&
                                       e.EntityId == parameters.EntityId &&
                                       e.Action == parameters.Action &&
                                       e.ActionDescription == parameters.ActionDescription, ct));
                dedupScope.Complete();
                if (alreadyLogged)
                {
                    return;
                }
            }

            var effectiveParameters = parameters;
            if (!effectiveParameters.StoreId.HasValue)
            {
                var resolvedStoreId = await TryResolveParentStoreIdAsync(parameters, ct)
                    ?? storeContext?.GetStampStoreId();
                if (resolvedStoreId.HasValue)
                {
                    effectiveParameters = new LogAuditEntryParameters
                    {
                        StoreId = resolvedStoreId,
                        EntityType = parameters.EntityType,
                        EntityId = parameters.EntityId,
                        EntityReference = parameters.EntityReference,
                        Action = parameters.Action,
                        ActionDescription = parameters.ActionDescription,
                        FieldName = parameters.FieldName,
                        OldValue = parameters.OldValue,
                        NewValue = parameters.NewValue,
                        Changes = parameters.Changes,
                        UserId = parameters.UserId,
                        UserName = parameters.UserName,
                        UserEmail = parameters.UserEmail,
                        IpAddress = parameters.IpAddress,
                        UserAgent = parameters.UserAgent,
                        CorrelationId = parameters.CorrelationId,
                        Source = parameters.Source,
                        ParentEntityId = parameters.ParentEntityId,
                        ParentEntityType = parameters.ParentEntityType,
                        ExtendedData = parameters.ExtendedData
                    };
                }
            }

            await auditTrailService.LogAsync(effectiveParameters, ct);
        }
        catch (OperationCanceledException)
        {
            // Fault-isolated side-effect handler: never abort downstream notification handlers on cancellation.
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "AuditTrailHandler failed to record {Action} for {EntityType} ({EntityId}).",
                parameters.Action,
                parameters.EntityType,
                parameters.EntityId);
        }
    }

    private async Task<Guid?> TryResolveParentStoreIdAsync(LogAuditEntryParameters parameters, CancellationToken ct)
    {
        if (efCoreScopeProvider == null || !parameters.ParentEntityId.HasValue || parameters.ParentEntityId.Value == Guid.Empty)
        {
            return null;
        }

        if (string.Equals(parameters.ParentEntityType, "Invoice", StringComparison.Ordinal))
        {
            var invoiceId = parameters.ParentEntityId.Value;
            using var scope = efCoreScopeProvider.CreateScope();
            var storeId = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices.AsNoTracking()
                    .Where(i => i.Id == invoiceId)
                    .Select(i => i.StoreId)
                    .FirstOrDefaultAsync(ct));
            scope.Complete();
            return storeId;
        }

        if (string.Equals(parameters.ParentEntityType, "Order", StringComparison.Ordinal))
        {
            var orderId = parameters.ParentEntityId.Value;
            using var scope = efCoreScopeProvider.CreateScope();
            var storeId = await scope.ExecuteWithContextAsync(async db =>
                await db.Orders.AsNoTracking()
                    .Where(o => o.Id == orderId)
                    .Select(o => o.StoreId ?? o.Invoice!.StoreId)
                    .FirstOrDefaultAsync(ct));
            scope.Complete();
            return storeId;
        }

        return null;
    }

    private static string ShortId(Guid id) => id.ToString("N")[..8];

    private static string MaskCode(string? code) =>
        GiftCardCodeMask.Mask(code);
}
