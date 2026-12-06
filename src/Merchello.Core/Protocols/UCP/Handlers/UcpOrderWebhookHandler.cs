using System.Collections.Concurrent;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Protocols.UCP.Handlers;

/// <summary>
/// Handles order status changes and shipment events for UCP orders,
/// sending signed webhooks to the agent's webhook URL.
/// Runs at priority 3000 (after standard webhooks at 2000).
/// </summary>
[NotificationHandlerPriority(3000)]
public class UcpOrderWebhookHandler(
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IWebhookSigner webhookSigner,
    ISigningKeyStore signingKeyStore,
    IHttpClientFactory httpClientFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<ProtocolSettings> protocolSettings,
    ILogger<UcpOrderWebhookHandler> logger,
    ICurrencyService? currencyService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IOptions<MerchelloSettings>? merchelloSettings = null)
    : INotificationAsyncHandler<OrderStatusChangedNotification>,
      INotificationAsyncHandler<ShipmentCreatedNotification>,
      INotificationAsyncHandler<ShipmentSavedNotification>,
      INotificationAsyncHandler<ShipmentStatusChangedNotification>
{
    private const int MaxDeliveredShipmentDedupEntries = 50_000;
    private static readonly TimeSpan DeliveredShipmentDedupWindow = TimeSpan.FromDays(7);
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> DeliveredShipmentNotifications = new();

    private readonly ProtocolSettings _protocolSettings = protocolSettings.Value;
    private readonly MerchelloSettings? _merchelloSettings = merchelloSettings?.Value;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    public async Task HandleAsync(OrderStatusChangedNotification notification, CancellationToken ct)
    {
        try
        {
            if (notification.OldStatus == notification.NewStatus)
            {
                return;
            }

            var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
            var effectiveUcp = GetEffectiveUcpSettings(runtimeSettings);
            if (!effectiveUcp.Capabilities.Order)
            {
                return;
            }

            await SendOrderWebhookAsync(
                notification.Order,
                DetermineEventType(notification.OldStatus, notification.NewStatus),
                effectiveUcp,
                runtimeSettings,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to handle OrderStatusChangedNotification for UCP webhook on order {OrderId}", notification.Order.Id);
        }
    }

    public async Task HandleAsync(ShipmentCreatedNotification notification, CancellationToken ct)
    {
        try
        {
            if (notification.Shipment.Status == ShipmentStatus.Cancelled)
            {
                return;
            }

            var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
            var effectiveUcp = GetEffectiveUcpSettings(runtimeSettings);
            if (!effectiveUcp.Capabilities.Order)
            {
                return;
            }

            var order = await invoiceService.GetOrderWithDetailsAsync(notification.Shipment.OrderId, ct);
            if (order != null)
            {
                await SendOrderWebhookAsync(order, "order.shipped", effectiveUcp, runtimeSettings, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to handle ShipmentCreatedNotification for UCP webhook on order {OrderId}", notification.Shipment.OrderId);
        }
    }

    public async Task HandleAsync(ShipmentStatusChangedNotification notification, CancellationToken ct)
    {
        try
        {
            if (notification.NewStatus != ShipmentStatus.Delivered ||
                notification.OldStatus == ShipmentStatus.Delivered)
            {
                return;
            }

            var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
            var effectiveUcp = GetEffectiveUcpSettings(runtimeSettings);
            if (!effectiveUcp.Capabilities.Order)
            {
                return;
            }

            if (!TryMarkShipmentDeliveredNotified(notification.Shipment.Id))
            {
                return;
            }

            var order = await invoiceService.GetOrderWithDetailsAsync(notification.Shipment.OrderId, ct);
            if (order != null)
            {
                await SendOrderWebhookAsync(order, "order.delivered", effectiveUcp, runtimeSettings, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to handle ShipmentStatusChangedNotification for UCP webhook on order {OrderId}", notification.Shipment.OrderId);
        }
    }

    public async Task HandleAsync(ShipmentSavedNotification notification, CancellationToken ct)
    {
        try
        {
            if (notification.Shipment.Status != ShipmentStatus.Delivered)
            {
                return;
            }

            var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
            var effectiveUcp = GetEffectiveUcpSettings(runtimeSettings);
            if (!effectiveUcp.Capabilities.Order)
            {
                return;
            }

            // Prevent duplicate order.delivered webhooks on subsequent saves of an already-delivered shipment
            if (!TryMarkShipmentDeliveredNotified(notification.Shipment.Id))
            {
                return;
            }

            var order = await invoiceService.GetOrderWithDetailsAsync(notification.Shipment.OrderId, ct);
            if (order != null)
            {
                await SendOrderWebhookAsync(order, "order.delivered", effectiveUcp, runtimeSettings, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to handle ShipmentSavedNotification for UCP webhook on order {OrderId}", notification.Shipment.OrderId);
        }
    }

    private async Task SendOrderWebhookAsync(
        Order order,
        string eventType,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct)
    {
        try
        {
            // Load the invoice with source metadata
            var invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
            if (invoice == null)
            {
                logger.LogDebug("Invoice {InvoiceId} not found for order {OrderId}", order.InvoiceId, order.Id);
                return;
            }

            // Check if this is a UCP order
            if (invoice.Source?.Type != Constants.InvoiceSources.Ucp)
            {
                return;
            }

            // Get webhook URL from source metadata
            var webhookUrl = GetWebhookUrl(invoice.Source);
            if (string.IsNullOrEmpty(webhookUrl))
            {
                logger.LogDebug(
                    "No webhook URL configured for UCP invoice {InvoiceId}",
                    invoice.Id);
                return;
            }

            if (!UrlSecurityValidator.TryValidatePublicHttpUrl(
                    webhookUrl,
                    requireHttps: true,
                    out _,
                    out var urlError))
            {
                logger.LogWarning(
                    "Blocked UCP webhook for invoice {InvoiceId}. Disallowed URL {WebhookUrl}. Reason: {Reason}",
                    invoice.Id,
                    webhookUrl,
                    urlError);
                return;
            }

            logger.LogInformation(
                "Sending UCP order webhook for invoice {InvoiceId}, event: {EventType}",
                invoice.Id,
                eventType);

            // Build the UCP order payload
            var payload = BuildOrderPayload(invoice, eventType, effectiveUcp, runtimeSettings);
            var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);

            // Send the webhook
            await SendWebhookAsync(webhookUrl, payloadJson, eventType, invoice.Id, effectiveUcp, ct);
        }
        catch (Exception ex)
        {
            // Never let webhook failures break the main operation
            logger.LogError(ex, "Failed to send UCP order webhook for order {OrderId}", order.Id);
        }
    }

    private static string? GetWebhookUrl(InvoiceSource? source)
    {
        if (source?.Metadata == null)
        {
            return null;
        }

        return source.Metadata.TryGetValue(Constants.UcpMetadataKeys.WebhookUrl, out var url)
            ? url.UnwrapJsonElement()?.ToString()
            : null;
    }

    private object BuildOrderPayload(
        Invoice invoice,
        string eventType,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode)
            ? runtimeSettings?.Merchello?.StoreCurrencyCode ?? _merchelloSettings?.StoreCurrencyCode ?? "USD"
            : invoice.CurrencyCode;

        // Determine overall fulfillment status from orders
        var fulfillmentStatus = DetermineFulfillmentStatus(invoice.Orders);
        var paymentStatus = DeterminePaymentStatus(invoice);

        // Map line items from all orders (aligned with UCPProtocolAdapter.MapInvoiceToUcpOrder)
        var lineItems = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Product)
            .Select(li => new
            {
                id = li.Id.ToString(),
                product_id = li.ProductId?.ToString(),
                sku = li.Sku ?? string.Empty,
                name = li.Name ?? string.Empty,
                quantity = new
                {
                    total = li.Quantity,
                    fulfilled = GetFulfilledQuantity(li, invoice.Orders)
                },
                totals = BuildTotalsArray(
                    currencyCode,
                    ("subtotal", ToMinorUnits(li.Amount * li.Quantity, currencyCode)),
                    ("total", ToMinorUnits(li.Amount * li.Quantity, currencyCode))),
                status = GetLineItemStatus(li, invoice.Orders)
            })
            .ToList() ?? [];

        // Map fulfillment events from shipments
        var fulfillmentEvents = invoice.Orders?
            .SelectMany(o => o.Shipments ?? [])
            .Select(s => new
            {
                occurred_at = s.ShippedDate?.ToString("O") ?? s.DateCreated.ToString("O"),
                type = MapShipmentStatusToEventType(s.Status),
                line_items = s.LineItems?.Select(li => new
                {
                    id = li.Id.ToString(),
                    quantity = li.Quantity
                }).ToList(),
                tracking = !string.IsNullOrEmpty(s.TrackingNumber) ? new
                {
                    number = s.TrackingNumber,
                    url = s.TrackingUrl
                } : null
            })
            .ToList() ?? [];

        return new
        {
            ucp = new
            {
                version = effectiveUcp.Version,
                capabilities = new[]
                {
                    new UcpResponseCapability
                    {
                        Name = UcpCapabilityNames.Order,
                        Version = effectiveUcp.Version
                    }
                }
            },
            event_id = Guid.NewGuid().ToString(),
            created_time = DateTimeOffset.UtcNow.ToString("O"),
            @event = eventType,
            id = invoice.Id.ToString(),
            checkout_id = invoice.Source?.SessionId,
            permalink_url = BuildAbsoluteUrl($"/order/{invoice.Id}", runtimeSettings),
            line_items = lineItems,
            totals = BuildTotalsArray(
                currencyCode,
                ("subtotal", ToMinorUnits(invoice.SubTotal, currencyCode)),
                ("tax", ToMinorUnits(invoice.Tax, currencyCode)),
                ("total", ToMinorUnits(invoice.Total, currencyCode))),
            fulfillment = new
            {
                status = fulfillmentStatus,
                events = fulfillmentEvents
            },
            payment_status = paymentStatus
        };
    }

    private async Task SendWebhookAsync(
        string webhookUrl,
        string payload,
        string eventType,
        Guid invoiceId,
        UcpSettings effectiveUcp,
        CancellationToken ct)
    {
        var sendingNotification = new ProtocolWebhookSendingNotification(
            payload,
            webhookUrl,
            eventType,
            protocol: "ucp");

        if (await notificationPublisher.PublishCancelableAsync(sendingNotification, ct))
        {
            logger.LogInformation(
                "UCP webhook sending cancelled for invoice {InvoiceId} to {WebhookUrl}",
                invoiceId,
                webhookUrl);
            return;
        }

        var payloadToSend = sendingNotification.ModifiedPayload ?? sendingNotification.Entity;
        var keyId = await signingKeyStore.GetCurrentKeyIdAsync(ct);
        if (string.IsNullOrWhiteSpace(keyId))
        {
            logger.LogWarning(
                "Unable to send UCP webhook for invoice {InvoiceId}. No signing key is configured.",
                invoiceId);
            return;
        }

        var signature = await webhookSigner.SignAsync(payloadToSend, keyId, ct);

        var success = false;
        int? statusCode = null;
        string? errorMessage = null;
        var attemptedSend = false;

        try
        {
            var client = httpClientFactory.CreateClient("UcpWebhooks");
            var timeoutSeconds = effectiveUcp.WebhookTimeoutSeconds > 0
                ? effectiveUcp.WebhookTimeoutSeconds
                : 30;

            using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl);
            request.Content = new StringContent(payloadToSend, System.Text.Encoding.UTF8, "application/json");

            // Add UCP webhook headers
            request.Headers.Add("Request-Signature", signature);
            request.Headers.Add("X-UCP-Event", eventType);
            request.Headers.Add("X-UCP-Delivery-Id", Guid.NewGuid().ToString());
            request.Headers.Add("User-Agent", "Merchello-UCP/1.0");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            attemptedSend = true;
            using var response = await client.SendAsync(request, timeoutCts.Token);
            statusCode = (int)response.StatusCode;
            success = response.IsSuccessStatusCode;

            if (success)
            {
                logger.LogInformation(
                    "UCP webhook delivered successfully for invoice {InvoiceId} to {WebhookUrl}",
                    invoiceId,
                    webhookUrl);
            }
            else
            {
                errorMessage = $"Non-success status code: {(int)response.StatusCode}";
                logger.LogWarning(
                    "UCP webhook delivery failed for invoice {InvoiceId}. Status: {StatusCode}",
                    invoiceId,
                    response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            errorMessage = "Webhook request timed out";
            logger.LogWarning("UCP webhook delivery timed out for invoice {InvoiceId}", invoiceId);
        }
        catch (HttpRequestException ex)
        {
            errorMessage = ex.Message;
            logger.LogWarning(ex, "HTTP error sending UCP webhook for invoice {InvoiceId}", invoiceId);
        }
        finally
        {
            if (attemptedSend)
            {
                await notificationPublisher.PublishAsync(
                    new ProtocolWebhookSentNotification(
                        payloadToSend,
                        webhookUrl,
                        eventType,
                        protocol: "ucp",
                        success,
                        statusCode,
                        errorMessage),
                    ct);
            }
        }
    }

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
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to resolve DB-backed store settings for UCP order webhook handler; falling back to appsettings.");
            return null;
        }
    }

    private UcpSettings GetEffectiveUcpSettings(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var cfg = _protocolSettings.Ucp;
        var db = runtimeSettings?.Ucp;
        if (db == null)
        {
            return cfg;
        }

        return new UcpSettings
        {
            Version = cfg.Version,
            AllowedAgents = db.AllowedAgents ?? cfg.AllowedAgents,
            SigningKeyRotationDays = cfg.SigningKeyRotationDays,
            WebhookTimeoutSeconds = db.WebhookTimeoutSeconds ?? cfg.WebhookTimeoutSeconds,
            Capabilities = new UcpCapabilitySettings
            {
                Checkout = db.CapabilityCheckout ?? cfg.Capabilities.Checkout,
                Order = db.CapabilityOrder ?? cfg.Capabilities.Order,
                IdentityLinking = db.CapabilityIdentityLinking ?? cfg.Capabilities.IdentityLinking,
                Cart = db.CapabilityCart ?? cfg.Capabilities.Cart,
                CatalogSearch = db.CapabilityCatalogSearch ?? cfg.Capabilities.CatalogSearch,
                CatalogLookup = db.CapabilityCatalogLookup ?? cfg.Capabilities.CatalogLookup
            },
            Extensions = new UcpExtensionSettings
            {
                Discount = db.ExtensionDiscount ?? cfg.Extensions.Discount,
                Fulfillment = db.ExtensionFulfillment ?? cfg.Extensions.Fulfillment,
                BuyerConsent = db.ExtensionBuyerConsent ?? cfg.Extensions.BuyerConsent,
                Ap2Mandates = db.ExtensionAp2Mandates ?? cfg.Extensions.Ap2Mandates
            }
        };
    }

    private string BuildAbsoluteUrl(string path, MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var baseUri = ResolvePublicBaseUri(runtimeSettings);
        return new Uri(baseUri, path).ToString().TrimEnd('/');
    }

    private Uri ResolvePublicBaseUri(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var candidates = new[]
        {
            runtimeSettings?.Ucp?.PublicBaseUrl,
            _protocolSettings.PublicBaseUrl,
            runtimeSettings?.Merchello?.Store?.WebsiteUrl,
            _merchelloSettings?.Store?.WebsiteUrl
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var parsed) &&
                (parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                var builder = new UriBuilder(parsed)
                {
                    Scheme = Uri.UriSchemeHttps,
                    Port = parsed.Port == 80 ? 443 : parsed.Port
                };
                return new Uri(builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/");
            }
        }

        return new Uri("https://localhost/");
    }

    private static bool TryMarkShipmentDeliveredNotified(Guid shipmentId)
    {
        if (shipmentId == Guid.Empty)
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        if (DeliveredShipmentNotifications.Count >= MaxDeliveredShipmentDedupEntries)
        {
            foreach (var entry in DeliveredShipmentNotifications)
            {
                if (entry.Value <= now)
                {
                    DeliveredShipmentNotifications.TryRemove(entry.Key, out _);
                }
            }
        }

        return DeliveredShipmentNotifications.TryAdd(shipmentId, now.Add(DeliveredShipmentDedupWindow));
    }

    private static List<object> BuildTotalsArray(
        string currency,
        params (string Type, long Amount)[] totals)
    {
        return totals
            .Where(t => t.Amount != 0 || string.Equals(t.Type, "total", StringComparison.OrdinalIgnoreCase))
            .Select(t => (object)new
            {
                type = t.Type,
                amount = t.Amount,
                currency
            })
            .ToList();
    }

    private static string DetermineEventType(OrderStatus oldStatus, OrderStatus newStatus)
    {
        return newStatus switch
        {
            OrderStatus.Processing => "order.processing",
            OrderStatus.Shipped => "order.shipped",
            OrderStatus.Completed => "order.delivered",
            OrderStatus.Cancelled => "order.cancelled",
            _ => "order.updated"
        };
    }

    private static string DetermineFulfillmentStatus(ICollection<Order>? orders)
    {
        if (orders == null || orders.Count == 0)
        {
            return "unfulfilled";
        }

        var statuses = orders.Select(o => o.Status).ToList();

        if (statuses.All(s => s == OrderStatus.Completed))
        {
            return "fulfilled";
        }

        if (statuses.Any(s => s == OrderStatus.Shipped || s == OrderStatus.Completed))
        {
            return "partial";
        }

        if (statuses.Any(s => s == OrderStatus.Processing))
        {
            return "in_progress";
        }

        return "unfulfilled";
    }

    private string DeterminePaymentStatus(Invoice invoice)
    {
        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = invoice.Payments ?? [],
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });

        return status.Status switch
        {
            InvoicePaymentStatus.Paid => "paid",
            InvoicePaymentStatus.PartiallyPaid => "partially_paid",
            InvoicePaymentStatus.PartiallyRefunded => "partially_refunded",
            InvoicePaymentStatus.Refunded => "refunded",
            InvoicePaymentStatus.AwaitingPayment => "awaiting_payment",
            _ => "unpaid"
        };
    }

    private static int GetFulfilledQuantity(LineItem lineItem, ICollection<Order>? orders)
    {
        if (orders == null)
        {
            return 0;
        }

        return orders
            .SelectMany(o => o.Shipments ?? [])
            .Where(s => s.Status != ShipmentStatus.Cancelled)
            .SelectMany(s => s.LineItems ?? [])
            .Where(li => li.Id == lineItem.Id)
            .Sum(li => li.Quantity);
    }

    private static string GetLineItemStatus(LineItem lineItem, ICollection<Order>? orders)
    {
        var fulfilled = GetFulfilledQuantity(lineItem, orders);
        if (fulfilled >= lineItem.Quantity)
        {
            return "fulfilled";
        }

        return fulfilled > 0 ? "partial" : "unfulfilled";
    }

    private static string MapShipmentStatusToEventType(ShipmentStatus status)
    {
        return status switch
        {
            ShipmentStatus.Preparing => ProtocolFulfillmentEventTypes.Processing,
            ShipmentStatus.Shipped => ProtocolFulfillmentEventTypes.Shipped,
            ShipmentStatus.Delivered => ProtocolFulfillmentEventTypes.Delivered,
            ShipmentStatus.Cancelled => ProtocolFulfillmentEventTypes.Canceled,
            _ => ProtocolFulfillmentEventTypes.Processing
        };
    }

    private long ToMinorUnits(decimal amount, string currencyCode)
    {
        return currencyService != null
            ? currencyService.ToMinorUnits(amount, currencyCode)
            : (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);
    }
}
