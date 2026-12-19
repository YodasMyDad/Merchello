using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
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
using Merchello.Core.Protocols.Webhooks.Interfaces;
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
/// Sends RFC 9421 + Standard Webhooks signed UCP v2026-08-25 Order lifecycle webhooks
/// when order status, shipment status, or refund adjustments occur on UCP-sourced invoices.
/// </summary>
[NotificationHandlerPriority(3000)]
public class UcpOrderWebhookHandler(
    IInvoiceService invoiceService,
    IUcpOrderMapper orderMapper,
    IUcpHttpMessageSigner httpMessageSigner,
    ISigningKeyStore signingKeyStore,
    IHttpClientFactory httpClientFactory,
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
    private const int MaxDeliveryAttempts = 3;
    private static readonly TimeSpan DeliveredNotificationDedupTtl = TimeSpan.FromDays(7);
    private const int MaxDeliveredNotificationDedupEntries = 50_000;
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> DeliveredShipmentNotifications = new();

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

    private async Task<bool> SendOrderWebhookAsync(Invoice invoice, string eventType, CancellationToken ct)
    {
        var storeTarget = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, ct);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeTarget);

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = BuildEffectiveUcpSettings(runtimeSettings);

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

        var webhookId = Guid.NewGuid().ToString();
        var publicBaseUrl = ResolvePublicBaseUrl(runtimeSettings);
        var orderPayloadNode = orderMapper.MapInvoiceToUcpOrder(
            invoice,
            effectiveUcp.Version,
            publicBaseUrl,
            runtimeSettings);
        orderPayloadNode["event"] = eventType;
        orderPayloadNode["event_id"] = webhookId;
        orderPayloadNode["created_time"] = DateTimeOffset.UtcNow.ToString("O");
        var payloadJson = orderPayloadNode.ToJsonString(JsonOptions);

        var keyId = await signingKeyStore.GetCurrentKeyIdAsync(ct);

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

        var finalPayload = sendingNotification.ModifiedPayload ?? payloadJson;
        var payloadBytes = Encoding.UTF8.GetBytes(finalPayload);

        var businessProfileUrl = $"{publicBaseUrl.TrimEnd('/')}{ProtocolWellKnownPaths.Ucp}";

        var client = httpClientFactory.CreateClient("UcpWebhooks");
        var timeoutSeconds = Math.Max(1, effectiveUcp.WebhookTimeoutSeconds);

        var success = false;
        int? statusCode = null;
        string? errorMessage = null;
        var sendAttempted = false;

        try
        {
            for (var attempt = 1; attempt <= MaxDeliveryAttempts; attempt++)
            {
                var webhookTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

                using var request = new HttpRequestMessage(HttpMethod.Post, validatedUri);
                request.Content = new ByteArrayContent(payloadBytes);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
                {
                    CharSet = "utf-8"
                };

                // Standard Webhooks + UCP v2026-08-25 headers
                request.Headers.TryAddWithoutValidation(ProtocolHeaders.UcpAgent, $"profile=\"{businessProfileUrl}\"");
                request.Headers.TryAddWithoutValidation(ProtocolHeaders.WebhookId, webhookId);
                request.Headers.TryAddWithoutValidation(ProtocolHeaders.WebhookTimestamp, webhookTimestamp);
                request.Headers.TryAddWithoutValidation("User-Agent", $"Merchello-UCP/{effectiveUcp.Version}");

                // Sign with RFC 9421 + RFC 9530 Content-Digest over exact transmitted payload bytes
                await httpMessageSigner.SignRequestAsync(request, payloadBytes, keyId, ct);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

                sendAttempted = true;
                try
                {
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                    statusCode = (int)response.StatusCode;
                    success = response.IsSuccessStatusCode;

                    if (success)
                    {
                        logger.LogInformation(
                            "Sent UCP webhook {EventType} for order {InvoiceId} to {WebhookUrl} (Status: {StatusCode}, Attempt: {Attempt})",
                            eventType, invoice.Id, webhookUrl, statusCode, attempt);
                        break;
                    }

                    errorMessage = $"HTTP {statusCode}";
                    var isTransient = statusCode is >= 500 or 408 or 429;
                    logger.LogWarning(
                        "UCP webhook {EventType} for order {InvoiceId} to {WebhookUrl} failed with status {StatusCode} (Attempt {Attempt}/{MaxAttempts})",
                        eventType, invoice.Id, webhookUrl, statusCode, attempt, MaxDeliveryAttempts);

                    if (!isTransient || attempt == MaxDeliveryAttempts)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    logger.LogWarning(
                        ex,
                        "UCP webhook {EventType} for order {InvoiceId} to {WebhookUrl} failed on attempt {Attempt}/{MaxAttempts}",
                        eventType, invoice.Id, webhookUrl, attempt, MaxDeliveryAttempts);

                    if (attempt == MaxDeliveryAttempts)
                    {
                        break;
                    }
                }

                // Short bounded exponential backoff (200ms, 800ms) for transient delivery failures
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            if (sendAttempted)
            {
                await notificationPublisher.PublishAsync(
                    new ProtocolWebhookSentNotification(
                        finalPayload,
                        webhookUrl,
                        eventType,
                        ProtocolAliases.Ucp,
                        success,
                        statusCode,
                        errorMessage),
                    ct);
            }
        }

        return success;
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
        if (storeSettingsService == null)
        {
            return null;
        }

        try
        {
            return await storeSettingsService.GetRuntimeSettingsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to load runtime store settings for UCP webhook; falling back to appsettings.");
            return null;
        }
    }

    private UcpSettings BuildEffectiveUcpSettings(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var db = runtimeSettings?.Ucp;
        var cfg = _protocolSettings.Ucp;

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

    private string ResolvePublicBaseUrl(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var candidates = new[]
        {
            runtimeSettings?.Ucp.PublicBaseUrl,
            _protocolSettings.PublicBaseUrl,
            runtimeSettings?.Merchello.Store.WebsiteUrl,
            _merchelloSettings.Store.WebsiteUrl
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
