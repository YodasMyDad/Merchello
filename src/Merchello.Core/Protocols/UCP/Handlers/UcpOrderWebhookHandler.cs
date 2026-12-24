using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Protocols.UCP.Handlers;

/// <summary>
/// Queues signed UCP v2026-08-25 Order lifecycle webhooks when order status, shipment status, or refund
/// adjustments occur on UCP-sourced invoices. <see cref="IUcpWebhookDeliveryService"/> signs and sends them.
/// </summary>
[NotificationHandlerPriority(3000)]
public class UcpOrderWebhookHandler(
    IInvoiceService invoiceService,
    IUcpOrderMapper orderMapper,
    IUcpWebhookDeliveryService webhookDeliveryService,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<ProtocolSettings> protocolSettings,
    ILogger<UcpOrderWebhookHandler> logger,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) :
    INotificationAsyncHandler<OrderStatusChangedNotification>,
    INotificationAsyncHandler<ShipmentCreatedNotification>,
    INotificationAsyncHandler<ShipmentSavedNotification>,
    INotificationAsyncHandler<ShipmentStatusChangedNotification>,
    INotificationAsyncHandler<PaymentRefundedNotification>
{
    private static readonly TimeSpan DeliveredNotificationDedupTtl = TimeSpan.FromDays(7);
    private const int MaxDeliveredNotificationDedupEntries = 50_000;
    private const int MaxOrderReads = 20;
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> DeliveredShipmentNotifications = new();

    /// <summary>
    /// How long an event that could not be stored is tried again.
    /// </summary>
    private static readonly TimeSpan KeepUnstoredEventsFor = TimeSpan.FromDays(1);
    private const int MaxUnstoredEvents = 1_000;

    /// <summary>
    /// Events that could not be stored, with the time of the first try. Only in memory: the database did not take them.
    /// </summary>
    private static readonly ConcurrentDictionary<(Guid InvoiceId, string EventType), DateTimeOffset> UnstoredEvents = new();

    private readonly ProtocolSettings _protocolSettings = protocolSettings.Value;
    private readonly MerchelloSettings _merchelloSettings = merchelloSettings?.Value ?? new MerchelloSettings();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
    {
        try
        {
            var order = notification.Order;
            var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
            if (invoice == null || !IsUcpOrder(invoice))
            {
                return;
            }

            var eventType = MapOrderStatusToEventType(notification.NewStatus);
            await SendOrderWebhookAsync(invoice, eventType, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error handling OrderStatusChangedNotification for UCP webhook on order {OrderId}", notification.Order.Id);
        }
    }

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
    {
        try
        {
            var shipment = notification.Shipment;
            if (shipment.Status == ShipmentStatus.Cancelled)
            {
                return;
            }

            var order = await invoiceService.GetOrderWithDetailsAsync(shipment.OrderId, ct);
            if (order == null)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
            if (invoice == null || !IsUcpOrder(invoice))
            {
                return;
            }

            var eventType = shipment.Status switch
            {
                ShipmentStatus.Preparing => "order.processing",
                ShipmentStatus.ReadyForPickup => "order.processing",
                ShipmentStatus.Delivered or ShipmentStatus.PickedUp => "order.delivered",
                _ => "order.shipped"
            };

            if (shipment.Status is ShipmentStatus.Delivered or ShipmentStatus.PickedUp)
            {
                if (IsShipmentDeliveredAlreadyNotified(shipment.Id))
                {
                    return;
                }

                var sent = await SendOrderWebhookAsync(invoice, eventType, ct);
                if (sent)
                {
                    MarkShipmentDeliveredNotified(shipment.Id);
                }
                return;
            }

            await SendOrderWebhookAsync(invoice, eventType, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error handling ShipmentCreatedNotification for UCP webhook on shipment {ShipmentId}", notification.Shipment.Id);
        }
    }

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
    {
        try
        {
            var shipment = notification.Shipment;
            if (notification.NewStatus == notification.OldStatus)
            {
                return;
            }

            var eventType = notification.NewStatus switch
            {
                ShipmentStatus.Shipped => "order.shipped",
                ShipmentStatus.ReadyForPickup => "order.processing",
                ShipmentStatus.Delivered or ShipmentStatus.PickedUp => "order.delivered",
                ShipmentStatus.Cancelled => "order.canceled",
                _ => null
            };

            if (eventType == null)
            {
                return;
            }

            var isTerminalDelivery = notification.NewStatus is ShipmentStatus.Delivered or ShipmentStatus.PickedUp;
            if (isTerminalDelivery &&
                IsShipmentDeliveredAlreadyNotified(shipment.Id))
            {
                return;
            }

            var order = await invoiceService.GetOrderWithDetailsAsync(shipment.OrderId, ct);
            if (order == null)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
            if (invoice == null || !IsUcpOrder(invoice))
            {
                return;
            }

            var sent = await SendOrderWebhookAsync(invoice, eventType, ct);
            if (sent && isTerminalDelivery)
            {
                MarkShipmentDeliveredNotified(shipment.Id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error handling ShipmentStatusChangedNotification for UCP webhook on shipment {ShipmentId}", notification.Shipment.Id);
        }
    }

    public async Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
    {
        try
        {
            var shipment = notification.Shipment;
            if (shipment.Status is not (ShipmentStatus.Delivered or ShipmentStatus.PickedUp))
            {
                return;
            }

            if (IsShipmentDeliveredAlreadyNotified(shipment.Id))
            {
                return;
            }

            var order = await invoiceService.GetOrderWithDetailsAsync(shipment.OrderId, ct);
            if (order == null)
            {
                return;
            }

            var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
            if (invoice == null || !IsUcpOrder(invoice))
            {
                return;
            }

            var sent = await SendOrderWebhookAsync(invoice, "order.delivered", ct);
            if (sent)
            {
                MarkShipmentDeliveredNotified(shipment.Id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error handling ShipmentSavedNotification for UCP webhook on shipment {ShipmentId}", notification.Shipment.Id);
        }
    }

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
    {
        try
        {
            var invoiceId = notification.RefundPayment.InvoiceId;
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice == null || !IsUcpOrder(invoice))
            {
                return;
            }

            await SendOrderWebhookAsync(invoice, "order.adjusted", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error handling PaymentRefundedNotification for UCP webhook on invoice {InvoiceId}", notification.RefundPayment.InvoiceId);
        }
    }

    internal static bool HasUnstoredEvents => !UnstoredEvents.IsEmpty;

    /// <summary>
    /// Tries again to store the events that could not be stored on this server. Each is built from the order as it is now.
    /// </summary>
    internal async Task StoreUnstoredEventsAsync(TimeSpan limit, CancellationToken ct)
    {
        using var allStores = storeContext?.BeginAllStoresScope();
        var started = Stopwatch.GetTimestamp();
        foreach (var (key, firstTry) in UnstoredEvents.OrderBy(e => e.Value))
        {
            if (Stopwatch.GetElapsedTime(started) >= limit)
            {
                return;
            }

            if (DateTimeOffset.UtcNow - firstTry > KeepUnstoredEventsFor)
            {
                UnstoredEvents.TryRemove(key, out _);
                logger.LogError("UCP webhook {EventType} for order {InvoiceId} could not be stored for a day and is lost", key.EventType, key.InvoiceId);
                continue;
            }

            // Removed first, so that a change that fails to store in the meantime is kept as a new entry.
            UnstoredEvents.TryRemove(key, out _);
            try
            {
                if (await invoiceService.GetInvoiceAsync(key.InvoiceId, ct) is { } invoice)
                {
                    await StoreOrderWebhookAsync(invoice, key.EventType, ct);
                }
            }
            catch (Exception ex)
            {
                UnstoredEvents.TryAdd(key, firstTry);
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    throw;
                }

                logger.LogWarning(ex, "UCP webhook {EventType} for order {InvoiceId} still cannot be stored", key.EventType, key.InvoiceId);
            }
        }
    }

    private async Task<bool> SendOrderWebhookAsync(Invoice invoice, string eventType, CancellationToken ct)
    {
        try
        {
            return await StoreOrderWebhookAsync(invoice, eventType, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var key = (invoice.Id, eventType);
            var isKept = UnstoredEvents.ContainsKey(key) ||
                         (UnstoredEvents.Count < MaxUnstoredEvents && UnstoredEvents.TryAdd(key, DateTimeOffset.UtcNow));
            logger.LogError(
                ex,
                isKept
                    ? "UCP webhook {EventType} for order {InvoiceId} could not be stored. The delivery job on this server tries again, unless the application stops first."
                    : "UCP webhook {EventType} for order {InvoiceId} could not be stored and is lost",
                eventType,
                invoice.Id);
            return false;
        }
    }

    private async Task<bool> StoreOrderWebhookAsync(Invoice invoice, string eventType, CancellationToken ct)
    {
        var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeTarget);

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = BuildEffectiveUcpSettings(runtimeSettings, _protocolSettings);

        if (!effectiveUcp.Capabilities.Order)
        {
            return false;
        }

        var webhookUrl = GetWebhookUrl(invoice);
        if (string.IsNullOrWhiteSpace(webhookUrl))
        {
            logger.LogDebug("No webhook URL configured for UCP order {InvoiceId}, skipping webhook", invoice.Id);
            return false;
        }

        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(
                webhookUrl,
                requireHttps: true,
                out var validatedUri,
                out var validationError) ||
            validatedUri == null)
        {
            logger.LogWarning(
                "Blocked UCP webhook for order {InvoiceId} to disallowed URL {WebhookUrl}: {Reason}",
                invoice.Id,
                webhookUrl,
                validationError);
            return false;
        }

        // Another server can store an event between reading the order and storing this one. The order is read again then,
        // so that the last event always has the newest state.
        for (var read = 1; read <= MaxOrderReads; read++)
        {
            var position = await webhookDeliveryService.GetPositionAsync(invoice.Id, ct);
            invoice = await invoiceService.GetInvoiceAsync(invoice.Id, ct) ?? invoice;
            var isStored = await QueueOrderWebhookAsync(
                invoice,
                eventType,
                webhookUrl,
                effectiveUcp,
                runtimeSettings,
                read < MaxOrderReads ? position : null,
                ct);
            if (isStored is { } result)
            {
                return result;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when the event was stored, false when a handler cancelled it, and null when the order must be read again.
    /// </summary>
    private async Task<bool?> QueueOrderWebhookAsync(
        Invoice invoice,
        string eventType,
        string webhookUrl,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        DateTime? readAtPosition,
        CancellationToken ct)
    {
        var webhookId = Guid.NewGuid();
        var publicBaseUrl = ResolvePublicBaseUrl(runtimeSettings, _protocolSettings, _merchelloSettings);
        var orderPayloadNode = orderMapper.MapInvoiceToUcpOrder(
            invoice,
            effectiveUcp.Version,
            publicBaseUrl,
            runtimeSettings);
        orderPayloadNode["event"] = eventType;
        orderPayloadNode["event_id"] = webhookId.ToString();
        orderPayloadNode["created_time"] = DateTimeOffset.UtcNow.ToString("O");
        var payloadJson = orderPayloadNode.ToJsonString(JsonOptions);

        // Publish cancelable "Before" notification
        var sendingNotification = new ProtocolWebhookSendingNotification(
            payloadJson,
            webhookUrl,
            eventType,
            ProtocolAliases.Ucp);

        if (await notificationPublisher.PublishCancelableAsync(sendingNotification, ct))
        {
            logger.LogInformation(
                "UCP webhook {EventType} for order {InvoiceId} cancelled by handler: {Reason}",
                eventType,
                invoice.Id,
                sendingNotification.CancelReason);
            return false;
        }

        var isStored = await webhookDeliveryService.QueueAsync(
            webhookId,
            invoice,
            eventType,
            webhookUrl,
            sendingNotification.ModifiedPayload ?? payloadJson,
            readAtPosition,
            ct);
        return isStored ? true : null;
    }

    private static bool IsUcpOrder(Invoice invoice)
        => string.Equals(invoice.Source?.Type, Constants.InvoiceSources.Ucp, StringComparison.OrdinalIgnoreCase);

    private static string? GetWebhookUrl(Invoice invoice)
    {
        if (invoice.Source?.Metadata == null)
        {
            return null;
        }

        if (invoice.Source.Metadata.TryGetValue(Constants.UcpMetadataKeys.WebhookUrl, out var urlObj))
        {
            return urlObj.UnwrapJsonElement()?.ToString();
        }

        return null;
    }

    private static string MapOrderStatusToEventType(OrderStatus status) => status switch
    {
        OrderStatus.Processing => "order.processing",
        OrderStatus.Shipped => "order.shipped",
        OrderStatus.Completed => "order.delivered",
        OrderStatus.Cancelled => "order.canceled",
        _ => "order.updated"
    };

    private async Task<MerchelloStoreRuntimeSettings?> GetRuntimeSettingsSafeAsync(CancellationToken ct)
    {
        return storeSettingsService == null ? null : await storeSettingsService.GetRuntimeSettingsAsync(ct);
    }

    internal static UcpSettings BuildEffectiveUcpSettings(MerchelloStoreRuntimeSettings? runtimeSettings, ProtocolSettings protocolSettings)
    {
        var db = runtimeSettings?.Ucp;
        var cfg = protocolSettings.Ucp;

        return new UcpSettings
        {
            Version = cfg.Version,
            AllowedAgents = db?.AllowedAgents ?? cfg.AllowedAgents,
            SigningKeyRotationDays = cfg.SigningKeyRotationDays,
            WebhookTimeoutSeconds = db?.WebhookTimeoutSeconds ?? cfg.WebhookTimeoutSeconds,
            Capabilities = new UcpCapabilitySettings
            {
                Checkout = db?.CapabilityCheckout ?? cfg.Capabilities.Checkout,
                Order = db?.CapabilityOrder ?? cfg.Capabilities.Order,
                IdentityLinking = db?.CapabilityIdentityLinking ?? cfg.Capabilities.IdentityLinking,
                Cart = db?.CapabilityCart ?? cfg.Capabilities.Cart,
                CatalogSearch = db?.CapabilityCatalogSearch ?? cfg.Capabilities.CatalogSearch,
                CatalogLookup = db?.CapabilityCatalogLookup ?? cfg.Capabilities.CatalogLookup
            },
            Extensions = new UcpExtensionSettings
            {
                Discount = db?.ExtensionDiscount ?? cfg.Extensions.Discount,
                Fulfillment = db?.ExtensionFulfillment ?? cfg.Extensions.Fulfillment,
                BuyerConsent = db?.ExtensionBuyerConsent ?? cfg.Extensions.BuyerConsent,
                Ap2Mandates = db?.ExtensionAp2Mandates ?? cfg.Extensions.Ap2Mandates
            }
        };
    }

    internal static string ResolvePublicBaseUrl(
        MerchelloStoreRuntimeSettings? runtimeSettings,
        ProtocolSettings protocolSettings,
        MerchelloSettings merchelloSettings)
    {
        var candidates = new[]
        {
            runtimeSettings?.Ucp.PublicBaseUrl,
            protocolSettings.PublicBaseUrl,
            runtimeSettings?.Merchello.Store.WebsiteUrl,
            merchelloSettings.Store.WebsiteUrl
        };

        foreach (var candidate in candidates)
        {
            if (StoreUrlHelper.NormalizeStoreBaseUrl(candidate) is { } normalized)
            {
                return normalized;
            }
        }

        return "https://localhost";
    }

    private static bool IsShipmentDeliveredAlreadyNotified(Guid shipmentId)
    {
        var now = DateTimeOffset.UtcNow;
        if (DeliveredShipmentNotifications.TryGetValue(shipmentId, out var expiry))
        {
            if (expiry > now)
            {
                return true;
            }

            DeliveredShipmentNotifications.TryRemove(new KeyValuePair<Guid, DateTimeOffset>(shipmentId, expiry));
        }

        return false;
    }

    private static void MarkShipmentDeliveredNotified(Guid shipmentId)
    {
        var now = DateTimeOffset.UtcNow;
        if (DeliveredShipmentNotifications.Count >= MaxDeliveredNotificationDedupEntries)
        {
            foreach (var entry in DeliveredShipmentNotifications)
            {
                if (entry.Value <= now)
                {
                    DeliveredShipmentNotifications.TryRemove(entry.Key, out _);
                }
            }
        }

        DeliveredShipmentNotifications[shipmentId] = now.Add(DeliveredNotificationDedupTtl);
    }
}
