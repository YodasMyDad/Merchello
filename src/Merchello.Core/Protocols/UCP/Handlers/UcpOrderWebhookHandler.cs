using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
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
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.UCP.Handlers;

/// <summary>
/// Queues signed UCP v2026-08-25 Order lifecycle webhooks when the order is created, and when order status, shipment status, or refund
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
    IMerchelloMultiStoreService? multiStoreService = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) :
    INotificationAsyncHandler<ProtocolSessionCompletedNotification>,
    INotificationAsyncHandler<OrderStatusChangedNotification>,
    INotificationAsyncHandler<ShipmentCreatedNotification>,
    INotificationAsyncHandler<ShipmentSavedNotification>,
    INotificationAsyncHandler<ShipmentStatusChangedNotification>,
    INotificationAsyncHandler<PaymentRefundedNotification>,
    INotificationAsyncHandler<PaymentRefundFailedNotification>
{
    private static readonly TimeSpan DeliveredNotificationDedupTtl = TimeSpan.FromDays(7);
    private const int MaxDeliveredNotificationDedupEntries = 50_000;
    private const int MaxOrderReads = 20;
    private const string DeliveredEvent = "order.delivered";
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> DeliveredShipmentNotifications = new();

    /// <summary>
    /// How long an event that could not be stored is tried again.
    /// </summary>
    private static readonly TimeSpan KeepUnstoredEventsFor = TimeSpan.FromDays(1);
    private const int MaxUnstoredEvents = 1_000;

    /// <summary>
    /// Events that could not be stored. Only in memory: the database did not take them.
    /// </summary>
    private static readonly ConcurrentDictionary<UcpEventSource, UnstoredUcpEvent> UnstoredEvents = new();

    private readonly ProtocolSettings _protocolSettings = protocolSettings.Value;
    private readonly MerchelloSettings _merchelloSettings = merchelloSettings?.Value ?? new MerchelloSettings();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task HandleAsync(ProtocolSessionCompletedNotification notification, CancellationToken ct)
    {
        if (!string.Equals(notification.Protocol, ProtocolAliases.Ucp, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(notification.OrderId, out var invoiceId))
        {
            return;
        }

        await SendAsync(new UcpEventSource(UcpEventSource.OrderCreated, InvoiceId: invoiceId), ct);
    }

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
    {
        await SendAsync(new UcpEventSource(MapOrderStatusToEventType(notification.NewStatus), InvoiceId: notification.Order.InvoiceId), ct);
    }

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
    {
        if (notification.Shipment.Status == ShipmentStatus.Cancelled)
        {
            return;
        }

        var eventType = notification.Shipment.Status switch
        {
            ShipmentStatus.Preparing or ShipmentStatus.ReadyForPickup => "order.processing",
            ShipmentStatus.Delivered or ShipmentStatus.PickedUp => DeliveredEvent,
            _ => "order.shipped"
        };
        await SendAsync(ForShipment(eventType, notification.Shipment), ct);
    }

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
    {
        var eventType = notification.NewStatus switch
        {
            ShipmentStatus.Shipped => "order.shipped",
            ShipmentStatus.ReadyForPickup => "order.processing",
            ShipmentStatus.Delivered or ShipmentStatus.PickedUp => DeliveredEvent,
            ShipmentStatus.Cancelled => "order.canceled",
            _ => null
        };
        if (eventType == null || notification.NewStatus == notification.OldStatus)
        {
            return;
        }

        await SendAsync(ForShipment(eventType, notification.Shipment), ct);
    }

    public async Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
    {
        if (notification.Shipment.Status is not (ShipmentStatus.Delivered or ShipmentStatus.PickedUp))
        {
            return;
        }

        await SendAsync(ForShipment(DeliveredEvent, notification.Shipment), ct);
    }

    public async Task HandleAsync(PaymentRefundedNotification notification, CancellationToken ct)
    {
        await SendAsync(new UcpEventSource("order.adjusted", InvoiceId: notification.RefundPayment.InvoiceId), ct);
    }

    /// <summary>
    /// The agent was told that the refund was made. The order now has it, or the part that failed, as failed.
    /// </summary>
    public async Task HandleAsync(PaymentRefundFailedNotification notification, CancellationToken ct)
    {
        await SendAsync(new UcpEventSource("order.adjusted", InvoiceId: notification.RefundPayment.InvoiceId), ct);
    }

    internal static bool HasUnstoredEvents => !UnstoredEvents.IsEmpty;

    /// <summary>
    /// Tries again to store the events that could not be stored on this server. Each is built from the order as it is now.
    /// </summary>
    internal async Task StoreUnstoredEventsAsync(TimeSpan limit, CancellationToken ct)
    {
        using var allStores = storeContext?.BeginAllStoresScope();
        var started = Stopwatch.GetTimestamp();
        foreach (var (source, unstored) in UnstoredEvents.OrderBy(e => e.Value.FirstTry))
        {
            if (Stopwatch.GetElapsedTime(started) >= limit)
            {
                return;
            }

            if (DateTimeOffset.UtcNow - unstored.FirstTry > KeepUnstoredEventsFor)
            {
                UnstoredEvents.TryRemove(source, out _);
                logger.LogError("UCP webhook for {Event} could not be stored for a day and is lost", source);
                continue;
            }

            // Removed first, so that a change that fails to store in the meantime is kept as a new entry.
            UnstoredEvents.TryRemove(source, out _);
            try
            {
                await StoreAsync(source, unstored.EventId, ct);
            }
            catch (Exception ex)
            {
                UnstoredEvents.TryAdd(source, unstored);
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    throw;
                }

                logger.LogWarning(ex, "UCP webhook for {Event} still cannot be stored", source);
            }
        }
    }

    private static UcpEventSource ForShipment(string eventType, Shipment shipment) =>
        new(eventType, OrderId: shipment.OrderId, DeliveredShipmentId: eventType == DeliveredEvent ? shipment.Id : null);

    private Task SendAsync(UcpEventSource source, CancellationToken ct) => SendAsync(source, source.CreateEventId(), ct);

    /// <summary>
    /// Stores the event, or keeps it for the delivery job when the order cannot be read or the event cannot be stored.
    /// </summary>
    private async Task SendAsync(UcpEventSource source, Guid eventId, CancellationToken ct)
    {
        Invoice? invoice = null;
        try
        {
            if (source.DeliveredShipmentId is { } shipmentId && IsShipmentDeliveredAlreadyNotified(shipmentId))
            {
                await FinishKnownDeliveryAsync(source, ct);
                return;
            }

            invoice = await FindUcpOrderAsync(source, ct);
            if (invoice != null)
            {
                await StoreAsync(source, eventId, invoice, ct);
            }
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw;
            }

            if (await TryKeepAsync(source, eventId, invoice?.StoreId, ex, ct))
            {
                return;
            }

            var isKept = UnstoredEvents.ContainsKey(source) || UnstoredEvents.Count < MaxUnstoredEvents;
            if (isKept)
            {
                // The last change gets its own ID: the event of the change before it may be stored after all.
                UnstoredEvents.AddOrUpdate(
                    source,
                    _ => new UnstoredUcpEvent(eventId, DateTimeOffset.UtcNow),
                    (_, earlier) => earlier with { EventId = eventId });
            }

            logger.LogError(
                ex,
                isKept
                    ? "UCP webhook for {Event} could not be stored. The delivery job on this server tries again, unless the application stops first."
                    : "UCP webhook for {Event} could not be stored and is lost",
                source);
        }
    }

    /// <summary>
    /// The agent has heard of this delivery, so nothing is left to do for it.
    /// </summary>
    private async Task FinishKnownDeliveryAsync(UcpEventSource source, CancellationToken ct)
    {
        try
        {
            var invoiceId = source.InvoiceId ??
                (source.OrderId is { } orderId ? (await invoiceService.GetOrderWithDetailsAsync(orderId, ct))?.InvoiceId : null);
            if (efCoreScopeProvider != null && invoiceId is { } id)
            {
                await UnfinishedWorkStore.FinishEntryAsync(
                    efCoreScopeProvider,
                    id,
                    UnfinishedWork.UcpOrderEventKey,
                    UcpOrderEventFollowUp.Token(source.EventType, source.DeliveredShipmentId),
                    logger);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The job removes the mark later, because the event is stored
            logger.LogDebug(ex, "Could not read the order of the UCP event {Event}, which is stored already", source);
        }
    }

    /// <summary>
    /// Keeps the event in the database when its content could not be read or stored.
    /// </summary>
    private async Task<bool> TryKeepAsync(UcpEventSource source, Guid eventId, Guid? storeId, Exception reason, CancellationToken ct)
    {
        if (efCoreScopeProvider == null)
        {
            return false;
        }

        try
        {
            await new UcpKeptEvents(efCoreScopeProvider, storeContext, logger).KeepAsync(eventId, source, storeId, ct);
            logger.LogWarning(reason, "The UCP webhook for {Event} could not be stored with its content. It is kept; the background job adds its content and sends it", source);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The UCP webhook for {Event} could not be kept in the database", source);
            return false;
        }
    }

    /// <summary>
    /// Adds the content of the events that the database holds without it.
    /// </summary>
    internal Task CompleteKeptEventsAsync(TimeSpan limit, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        return efCoreScopeProvider == null
            ? Task.CompletedTask
            : new UcpKeptEvents(efCoreScopeProvider, storeContext, logger)
                .CompleteAsync(this, () => Stopwatch.GetElapsedTime(started) >= limit, ct);
    }

    internal async Task StoreAsync(UcpEventSource source, Guid eventId, CancellationToken ct, bool clearUnfinishedMark = true)
    {
        if (await FindUcpOrderAsync(source, ct) is { } invoice)
        {
            await StoreAsync(source, eventId, invoice, ct, clearUnfinishedMark);
        }
    }

    private async Task StoreAsync(UcpEventSource source, Guid eventId, Invoice invoice, CancellationToken ct, bool clearUnfinishedMark = true)
    {
        if (await StoreOrderWebhookAsync(invoice, source.EventType, eventId, ct, clearUnfinishedMark) && source.DeliveredShipmentId is { } shipmentId)
        {
            MarkShipmentDeliveredNotified(shipmentId);
        }
    }

    /// <summary>
    /// The order to report, or null when no agent has to hear of it.
    /// </summary>
    private async Task<Invoice?> FindUcpOrderAsync(UcpEventSource source, CancellationToken ct)
    {
        if (source.DeliveredShipmentId is { } deliveredShipmentId && IsShipmentDeliveredAlreadyNotified(deliveredShipmentId))
        {
            return null;
        }

        var invoiceId = source.InvoiceId;
        if (source.OrderId is { } orderId)
        {
            invoiceId = (await invoiceService.GetOrderWithDetailsAsync(orderId, ct))?.InvoiceId;
        }

        return invoiceId != null && await invoiceService.GetInvoiceAsync(invoiceId.Value, ct) is { } invoice && IsUcpOrder(invoice)
            ? invoice
            : null;
    }

    private async Task<bool> StoreOrderWebhookAsync(
        Invoice invoice,
        string eventType,
        Guid webhookId,
        CancellationToken ct,
        bool clearUnfinishedMark = true)
    {
        var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeTarget);

        // Read before loading the latest order snapshot: a mutation saved after this gets a newer mark and stays.
        var unfinishedWork = clearUnfinishedMark
            ? UnfinishedWork.Get(invoice.ExtendedData, UnfinishedWork.UcpOrderEventKey)
            : null;

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = BuildEffectiveUcpSettings(runtimeSettings, _protocolSettings);

        if (!effectiveUcp.Capabilities.Order)
        {
            await ClearUnfinishedWorkAsync(invoice.Id, unfinishedWork);
            return false;
        }

        var webhookUrl = GetWebhookUrl(invoice);
        if (string.IsNullOrWhiteSpace(webhookUrl))
        {
            logger.LogDebug("No webhook URL configured for UCP order {InvoiceId}, skipping webhook", invoice.Id);
            await ClearUnfinishedWorkAsync(invoice.Id, unfinishedWork);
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
            await ClearUnfinishedWorkAsync(invoice.Id, unfinishedWork);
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
                webhookId,
                webhookUrl,
                effectiveUcp,
                runtimeSettings,
                read < MaxOrderReads ? position : null,
                ct);
            if (isStored is { } result)
            {
                await ClearUnfinishedWorkAsync(invoice.Id, unfinishedWork);
                return result;
            }
        }

        return false;
    }

    private Task ClearUnfinishedWorkAsync(Guid invoiceId, UnfinishedWork? unfinishedWork) =>
        unfinishedWork != null && efCoreScopeProvider != null
            ? UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.UcpOrderEventKey, logger, unfinishedWork)
            : Task.CompletedTask;

    /// <summary>
    /// Returns true when the event was stored, false when a handler cancelled it, and null when the order must be read again.
    /// </summary>
    private async Task<bool?> QueueOrderWebhookAsync(
        Invoice invoice,
        string eventType,
        Guid webhookId,
        string webhookUrl,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        DateTime? readAtPosition,
        CancellationToken ct)
    {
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

    internal static string MapOrderStatusToEventType(OrderStatus status) => status switch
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
