using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.ShipBob.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shared.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Fulfilment.Providers.ShipBob;

/// <summary>
/// ShipBob fulfilment provider implementation.
/// Supports all fulfilment operations: orders, webhooks, polling, products, inventory.
/// </summary>
public sealed class ShipBobFulfilmentProvider : FulfilmentProviderBase, IDisposable
{
    private readonly ILogger<ShipBobFulfilmentProvider> _logger;
    private readonly IHttpClientFactory? _httpClientFactory;
    private ShipBobSettings? _settings;
    private ShipBobApiClient? _apiClient;
    private bool _disposed;

    /// <summary>
    /// Marks a request built by the webhook simulator: its payload is the whole story, so ShipBob is not asked.
    /// Only read after the signature check, like the rest of the request.
    /// </summary>
    private const string SimulatedHeader = "x-merchello-simulated";

    private const string TopicHeader = "x-webhook-topic";

    /// <summary>
    /// Topic header of ShipBob API versions 1.0 and 2.0.
    /// </summary>
    private const string LegacyTopicHeader = "shipbob-topic";

    /// <summary>
    /// ShipBob gives a webhook 15 seconds before it counts as failed.
    /// </summary>
    private static readonly TimeSpan WebhookLookupTimeout = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static readonly string[] BlockedTagKeySubstrings =
    [
        "password",
        "secret",
        "token",
        "apikey",
        "api_key",
        "credential",
        "auth",
        "fingerprint",
        "privatekey",
        "private_key",
        "connectionstring"
    ];

    private static readonly HashSet<string> AllowedOrderExtendedDataTagKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "WarehouseId",
        "WarehouseName",
        "GiftMessage",
        "CustomerNotes",
        "PurchaseOrderNumber",
        "Priority"
    };

    public ShipBobFulfilmentProvider(
        ILogger<ShipBobFulfilmentProvider> logger,
        IHttpClientFactory? httpClientFactory = null)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
    }

    /// <inheritdoc />
    public override FulfilmentProviderMetadata Metadata => new()
    {
        Key = "shipbob",
        DisplayName = "ShipBob",
        Description = "Enterprise 3PL fulfilment with global distribution network. Supports order submission, real-time tracking via webhooks, inventory sync, and product catalog management.",
        Icon = "icon-truck",
        IconSvg = ProviderBrandLogoCatalog.ShipBob,
        SetupInstructions = """
            ## ShipBob Setup

            1. Log into your [ShipBob Dashboard](https://app.shipbob.com)
            2. Navigate to **Settings** → **Integrations** → **Developer API**
            3. Create a new **Personal Access Token** (PAT)
            4. Copy the **Channel ID** from your account settings
            5. For webhooks, copy the **Webhook Secret** (`whsec_...`) from your webhook configuration, exactly as ShipBob shows it

            ### Required Permissions

            Your PAT needs these scopes:
            - `orders_read`, `orders_write` - Create and manage orders
            - `products_read`, `products_write` - Sync product catalog
            - `inventory_read` - Retrieve inventory levels
            - `webhooks_read`, `webhooks_write` - Configure webhooks

            [ShipBob API Documentation](https://developer.shipbob.com)
            """,
        SupportsOrderSubmission = true,
        SupportsOrderCancellation = true,
        SupportsWebhooks = true,
        SupportsPolling = true,
        SupportsProductSync = true,
        SupportsInventorySync = true,
        CreatesShipmentOnSubmission = false,
        ApiStyle = FulfilmentApiStyle.Rest
    };

    #region Configuration

    /// <inheritdoc />
    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = "PersonalAccessToken",
                Label = "Personal Access Token",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true,
                Description = "API token from ShipBob Developer Settings",
                Placeholder = "pat_..."
            },
            new ProviderConfigurationField
            {
                Key = "ChannelId",
                Label = "Channel ID",
                FieldType = ConfigurationFieldType.Number,
                IsRequired = true,
                Description = "Your ShipBob channel identifier (found in Settings → Channels)"
            },
            new ProviderConfigurationField
            {
                Key = "WebhookSecret",
                Label = "Webhook Secret",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = false,
                IsSensitive = true,
                Description = "The secret ShipBob shows for your webhook, including the whsec_ part. Webhooks are refused without it."
            },
            new ProviderConfigurationField
            {
                Key = "ApiVersion",
                Label = "API Version",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "2026-01",
                Description = "ShipBob API version (default: 2026-01)"
            },
            new ProviderConfigurationField
            {
                Key = "DefaultFulfillmentCenterId",
                Label = "Default Fulfillment Center",
                FieldType = ConfigurationFieldType.Number,
                IsRequired = false,
                Description = "Optional: Force all orders to a specific fulfillment center"
            },
            new ProviderConfigurationField
            {
                Key = "EnableDebugLogging",
                Label = "Debug Logging",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false",
                Description = "Log API requests and responses for troubleshooting"
            },
            new ProviderConfigurationField
            {
                Key = "DefaultShippingMethod",
                Label = "Default Shipping Method",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "Standard",
                Description = "Fallback ShipBob shipping method when no category mapping matches"
            },
            new ProviderConfigurationField
            {
                Key = "ServiceCategoryMapping_Standard",
                Label = "Standard (4-7 days)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "Ground",
                Description = "ShipBob shipping method for Standard speed tier"
            },
            new ProviderConfigurationField
            {
                Key = "ServiceCategoryMapping_Express",
                Label = "Express (2-3 days)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "2-Day",
                Description = "ShipBob shipping method for Express speed tier"
            },
            new ProviderConfigurationField
            {
                Key = "ServiceCategoryMapping_Overnight",
                Label = "Overnight (next day)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "Overnight",
                Description = "ShipBob shipping method for Overnight speed tier"
            },
            new ProviderConfigurationField
            {
                Key = "ServiceCategoryMapping_Economy",
                Label = "Economy (8+ days)",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                DefaultValue = "Standard",
                Description = "ShipBob shipping method for Economy speed tier"
            }
        ]);
    }

    /// <inheritdoc />
    public override ValueTask ConfigureAsync(
        FulfilmentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        // Clean up existing client
        _apiClient?.Dispose();
        _apiClient = null;
        _settings = null;

        if (configuration?.SettingsJson == null)
        {
            _logger.LogDebug("ShipBob provider configured without settings");
            return base.ConfigureAsync(configuration, cancellationToken);
        }

        _settings = ShipBobSettings.FromJson(configuration.SettingsJson);

        if (_settings?.IsValid == true)
        {
            _apiClient = _httpClientFactory != null
                ? new ShipBobApiClient(_httpClientFactory.CreateClient("ShipBob"), _settings, _logger)
                : new ShipBobApiClient(_settings, _logger);
            _logger.LogDebug("ShipBob provider configured successfully for channel {ChannelId}", _settings.ChannelId);
        }
        else
        {
            _logger.LogWarning("ShipBob settings are invalid or incomplete");
        }

        return base.ConfigureAsync(configuration, cancellationToken);
    }

    /// <inheritdoc />
    public override async Task<FulfilmentConnectionTestResult> TestConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        if (_apiClient == null || _settings == null || !_settings.IsValid)
        {
            return FulfilmentConnectionTestResult.Failed("ShipBob provider not configured");
        }

        try
        {
            var result = await _apiClient.GetFulfillmentCentersAsync(cancellationToken);

            if (!result.Success || result.Data == null)
            {
                return FulfilmentConnectionTestResult.Failed(
                    result.Error?.GetDisplayMessage() ?? "Failed to connect to ShipBob",
                    result.Error?.Type);
            }

            return new FulfilmentConnectionTestResult
            {
                Success = true,
                ProviderVersion = _settings.ApiVersion,
                AccountName = $"Channel {_settings.ChannelId}",
                WarehouseCount = result.Data.Count
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error testing ShipBob connection");
            return FulfilmentConnectionTestResult.Failed($"Connection error: {ex.Message}");
        }
    }

    #endregion

    #region Orders

    /// <inheritdoc />
    public override async Task<FulfilmentOrderResult> SubmitOrderAsync(
        FulfilmentOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_apiClient == null || _settings == null || !_settings.IsValid)
        {
            return FulfilmentOrderResult.Refused("ShipBob provider not configured");
        }

        try
        {
            var shipBobRequest = MapToShipBobOrder(request);

            _logger.LogDebug("Submitting order {OrderNumber} to ShipBob", request.OrderNumber);

            var result = await _apiClient.CreateOrderAsync(shipBobRequest, cancellationToken);
            var isRefused = result.Error is { StatusCode: 400 or 401 or 403 or 404 or 429 } or { Type: "InvalidBaseUrl" };

            if (result.Error?.StatusCode == 422)
            {
                // ShipBob already has an order with this reference: an earlier attempt arrived but its answer did not.
                var existing = await _apiClient.GetOrdersByReferenceIdsAsync([shipBobRequest.ReferenceId], cancellationToken);
                var existingOrder = existing.Data?.FirstOrDefault(o =>
                    string.Equals(o.ReferenceId, shipBobRequest.ReferenceId, StringComparison.OrdinalIgnoreCase));
                if (existingOrder != null && ShipBobOrderMapper.MapStatus(existingOrder, "").MappedStatus == OrderStatus.Cancelled)
                {
                    return FulfilmentOrderResult.Refused(
                        "ShipBob already has this order and it was cancelled there. ShipBob does not accept the same order twice.",
                        "OrderCancelledAtProvider");
                }

                if (existingOrder != null)
                {
                    result = new ShipBobApiResult<ShipBobOrderResponse> { Success = true, Data = existingOrder };
                }

                isRefused = existing.Success && existingOrder == null;
            }

            if (!result.Success || result.Data == null)
            {
                _logger.LogWarning("Failed to submit order {OrderNumber} to ShipBob: {Error}",
                    request.OrderNumber, result.ErrorMessage);

                return FulfilmentOrderResult.Failed(
                    result.Error?.GetDisplayMessage() ?? "Failed to create order",
                    result.Error?.Type) with { IsRefused = isRefused };
            }

            var response = result.Data;

            _logger.LogInformation("Order {OrderNumber} submitted to ShipBob as {ShipBobOrderId}",
                request.OrderNumber, response.Id);

            return new FulfilmentOrderResult
            {
                Success = true,
                ProviderReference = response.Id.ToString(),
                ExtendedData = new Dictionary<string, object>
                {
                    ["ShipBobOrderNumber"] = response.OrderNumber ?? "",
                    ["ShipBobReferenceId"] = response.ReferenceId ?? "",
                    ["ShipBobStatus"] = response.Status ?? "",
                    ["ShipBobCreatedAt"] = response.CreatedDate?.ToString("O") ?? ""
                }
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error submitting order {OrderNumber} to ShipBob", request.OrderNumber);
            return FulfilmentOrderResult.Failed($"Error: {ex.Message}", "EXCEPTION");
        }
    }

    /// <inheritdoc />
    public override async Task<FulfilmentCancelResult> CancelOrderAsync(
        string providerReference,
        CancellationToken cancellationToken = default)
    {
        if (_apiClient == null || _settings == null || !_settings.IsValid)
        {
            return FulfilmentCancelResult.Failed("ShipBob provider not configured");
        }

        if (!int.TryParse(providerReference, out var orderId))
        {
            return FulfilmentCancelResult.Failed($"Invalid provider reference: {providerReference}");
        }

        try
        {
            // First get the order to find shipment IDs
            var orderResult = await _apiClient.GetOrderAsync(orderId, cancellationToken);

            if (!orderResult.Success || orderResult.Data == null)
            {
                return FulfilmentCancelResult.Failed(
                    orderResult.Error?.GetDisplayMessage() ?? "Failed to get order");
            }

            var order = orderResult.Data;

            // Check if order can be cancelled
            if (order.Status?.ToLowerInvariant() is "fulfilled" or "completed" or "delivered")
            {
                return FulfilmentCancelResult.Failed($"Cannot cancel order in {order.Status} status");
            }

            // Cancel each shipment
            var shipments = (order.Shipments ?? [])
                .Where(s => ShipBobStatusMapper.MapShipmentStatus(s.Status) != OrderStatus.Cancelled)
                .ToList();
            var errors = new List<string>();

            foreach (var shipment in shipments)
            {
                var cancelResult = await _apiClient.CancelShipmentAsync(shipment.Id, cancellationToken);

                if (!cancelResult.Success)
                {
                    errors.Add($"Shipment {shipment.Id}: {cancelResult.ErrorMessage}");
                }
            }

            if (errors.Count > 0)
            {
                return FulfilmentCancelResult.Failed(string.Join("; ", errors));
            }

            _logger.LogInformation("Cancelled ShipBob order {OrderId} ({ShipmentCount} shipments)",
                orderId, shipments.Count);

            return FulfilmentCancelResult.Succeeded();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cancelling ShipBob order {OrderId}", orderId);
            return FulfilmentCancelResult.Failed($"Error: {ex.Message}");
        }
    }

    private ShipBobOrderRequest MapToShipBobOrder(FulfilmentOrderRequest request)
    {
        return new ShipBobOrderRequest
        {
            ReferenceId = request.OrderId.ToString(),
            OrderNumber = request.OrderNumber,
            ShippingMethod = FirstText(request.ShippingServiceCode, _settings?.DefaultShippingMethod, "Standard"),
            PurchaseDate = request.OrderDateUtc ?? DateTime.UtcNow,
            RequestedDeliveryDate = request.RequestedDeliveryDate,
            FulfillmentCenterId = _settings?.DefaultFulfillmentCenterId,
            GiftMessage = request.IsGift ? request.GiftMessage : null,
            Recipient = new ShipBobRecipient
            {
                Name = request.ShippingAddress.Name ?? "Customer",
                Email = request.CustomerEmail,
                PhoneNumber = request.CustomerPhone ?? request.ShippingAddress.Phone,
                Address = new Models.ShipBobAddress
                {
                    Address1 = request.ShippingAddress.AddressOne,
                    Address2 = request.ShippingAddress.AddressTwo,
                    City = request.ShippingAddress.TownCity,
                    State = request.ShippingAddress.CountyState,
                    ZipCode = request.ShippingAddress.PostalCode,
                    Country = request.ShippingAddress.CountryCode,
                    CompanyName = request.ShippingAddress.Company
                }
            },
            Products = request.LineItems.Select(li => new ShipBobOrderProduct
            {
                // ShipBob finds the product by this reference and creates a new one when it matches nothing.
                ReferenceId = FirstText(li.Sku) ?? li.LineItemId.ToString(),
                Sku = li.Sku,
                Name = li.Name,
                Quantity = li.Quantity,
                UnitPrice = li.UnitPriceInStoreCurrency ?? li.UnitPrice,
                Gtin = li.Barcode
            }).ToList(),
            Tags = BuildOrderTags(request)
        };
    }

    private static string? FirstText(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static IReadOnlyList<ShipBobTag>? BuildOrderTags(FulfilmentOrderRequest request)
    {
        var tags = new List<ShipBobTag>();

        if (!string.IsNullOrWhiteSpace(request.InternalNotes))
        {
            tags.Add(new ShipBobTag { Name = "internal_notes", Value = request.InternalNotes });
        }

        if (!string.IsNullOrWhiteSpace(request.CustomerNote))
        {
            tags.Add(new ShipBobTag { Name = "customer_note", Value = request.CustomerNote });
        }

        if (!string.IsNullOrWhiteSpace(request.DeliveryInstructions))
        {
            tags.Add(new ShipBobTag { Name = "delivery_instructions", Value = request.DeliveryInstructions });
        }

        if (request.IsGift)
        {
            tags.Add(new ShipBobTag { Name = "is_gift", Value = "true" });
        }

        if (request.RequestedDeliveryDate.HasValue)
        {
            tags.Add(new ShipBobTag
            {
                Name = "requested_delivery",
                Value = request.RequestedDeliveryDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            });
        }

        // Only forward explicitly allowlisted safe extended-data tags and never leak secrets/SupplierDirect keys
        foreach (var (key, value) in request.ExtendedData)
        {
            if (value == null || !IsSafeOrderTagKey(key))
            {
                continue;
            }

            var unwrapped = value.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(unwrapped))
            {
                tags.Add(new ShipBobTag { Name = key, Value = unwrapped });
            }
        }

        return tags.Count > 0 ? tags : null;
    }

    private static bool IsSafeOrderTagKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (key.StartsWith("SupplierDirect:", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("Fulfilment:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var blocked in BlockedTagKeySubstrings)
        {
            if (key.Contains(blocked, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return AllowedOrderExtendedDataTagKeys.Contains(key) ||
               key.StartsWith("ShipBob:", StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region Webhooks

    /// <inheritdoc />
    public override async Task<bool> ValidateWebhookAsync(
        HttpRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_settings == null)
        {
            _logger.LogWarning("ShipBob webhook validation failed: provider not configured");
            return false;
        }

        // Fail closed when webhook secret is not configured
        if (string.IsNullOrWhiteSpace(_settings.WebhookSecret))
        {
            _logger.LogWarning("ShipBob webhook secret not configured - rejecting webhook request");
            return false;
        }

        try
        {
            // Read body for validation
            request.EnableBuffering();
            request.Body.Position = 0;

            using var reader = new StreamReader(request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync(cancellationToken);
            request.Body.Position = 0;

            var validator = new ShipBobWebhookValidator();
            var result = validator.Validate(request, body, _settings.WebhookSecret);

            if (!result.IsValid)
            {
                _logger.LogWarning("ShipBob webhook signature validation failed: {Error}", result.ErrorMessage);
            }

            return result.IsValid;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating ShipBob webhook");
            return false;
        }
    }

    /// <inheritdoc />
    public override async Task<FulfilmentWebhookResult> ProcessWebhookAsync(
        HttpRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Read body
            request.EnableBuffering();
            request.Body.Position = 0;

            using var reader = new StreamReader(request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync(cancellationToken);
            request.Body.Position = 0;

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return FailedWebhook("Invalid webhook payload");
            }

            var topic = FirstText(
                request.Headers[TopicHeader].FirstOrDefault(),
                request.Headers[LegacyTopicHeader].FirstOrDefault(),
                GetText(document.RootElement, "topic"));
            var mappedTopic = ShipBobStatusMapper.MapWebhookTopic(topic);
            var eventType = mappedTopic == "unknown" && topic != null ? topic : mappedTopic;

            _logger.LogDebug("Processing ShipBob webhook: {Topic} ({EventType})", topic, eventType);

            if (IsNotAboutOrders(topic))
            {
                return new FulfilmentWebhookResult { Success = true, EventType = eventType };
            }

            if (request.Headers.ContainsKey(SimulatedHeader))
            {
                return MapSimulatedWebhook(body, topic, eventType);
            }

            return await ReadOrderForWebhookAsync(document.RootElement, topic, eventType, cancellationToken);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Error parsing ShipBob webhook JSON");
            return new FulfilmentWebhookResult
            {
                Success = false,
                ErrorMessage = $"Invalid JSON: {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing ShipBob webhook");
            return new FulfilmentWebhookResult
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private static FulfilmentWebhookResult FailedWebhook(string error) => new() { Success = false, ErrorMessage = error };

    /// <summary>
    /// Returns, receiving and billing events carry nothing that Merchello records. They are accepted, because ShipBob
    /// switches off a webhook that keeps failing.
    /// </summary>
    private static bool IsNotAboutOrders(string? topic) =>
        topic != null &&
        (topic.StartsWith("return.", StringComparison.OrdinalIgnoreCase) ||
         topic.StartsWith("wro.", StringComparison.OrdinalIgnoreCase) ||
         topic.StartsWith("billing.", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Uses the event as a signal and asks ShipBob for the order. An event tells about one parcel, may arrive late, twice or
    /// out of order, and its payload is not documented. The order has the current state of every parcel.
    /// </summary>
    private async Task<FulfilmentWebhookResult> ReadOrderForWebhookAsync(
        JsonElement payload,
        string? topic,
        string eventType,
        CancellationToken cancellationToken)
    {
        if (_apiClient == null)
        {
            return FailedWebhook("ShipBob provider not configured");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WebhookLookupTimeout);

        try
        {
            var lookup = await FindOrderAsync(_apiClient, payload, topic, timeout.Token);
            if (lookup == null)
            {
                return FailedWebhook("Missing order reference in webhook");
            }

            if (lookup.Error?.StatusCode == 404)
            {
                _logger.LogInformation("ShipBob webhook {Topic} is about an order that ShipBob does not have", topic);
                return new FulfilmentWebhookResult { Success = true, EventType = eventType };
            }

            if (!lookup.Success || lookup.Data == null)
            {
                return FailedWebhook($"Could not read the order from ShipBob: {lookup.ErrorMessage}");
            }

            var order = lookup.Data;
            if (!Guid.TryParse(order.ReferenceId, out _))
            {
                _logger.LogDebug("ShipBob order {ShipBobOrderId} did not come from Merchello; webhook {Topic} ignored", order.Id, topic);
                return new FulfilmentWebhookResult { Success = true, EventType = eventType };
            }

            var providerReference = order.Id.ToString(CultureInfo.InvariantCulture);
            var shipmentUpdates = ShipBobOrderMapper.MapShipmentsTogether(order, providerReference);

            _logger.LogInformation("Processed ShipBob webhook {Topic} for order {ProviderReference}: {ShipmentUpdates} parcels",
                topic, providerReference, shipmentUpdates.Sum(update => 1 + (update.OtherShipments?.Count ?? 0)));

            return new FulfilmentWebhookResult
            {
                Success = true,
                EventType = eventType,
                StatusUpdates = [ShipBobOrderMapper.MapStatus(order, providerReference)],
                ShipmentUpdates = shipmentUpdates
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FailedWebhook("ShipBob did not return the order in time");
        }
    }

    /// <summary>
    /// Finds the order an event is about, or null when the payload names no order.
    /// </summary>
    private static async Task<ShipBobApiResult<ShipBobOrderResponse>?> FindOrderAsync(
        ShipBobApiClient apiClient,
        JsonElement payload,
        string? topic,
        CancellationToken cancellationToken)
    {
        var data = GetObject(payload, "data") ?? payload;
        var parcel = GetObject(data, "shipment");

        var orderId = GetId(data, "order_id") ??
                      (parcel is { } p ? GetId(p, "order_id") : null) ??
                      (GetObject(data, "order") is { } o ? GetId(o, "id") : null);
        var id = GetId(data, "id");
        var isParcelTopic = topic?.Contains("shipment", StringComparison.OrdinalIgnoreCase) == true;
        if (orderId == null && !isParcelTopic)
        {
            orderId = id;
        }

        if (orderId is { } knownOrderId)
        {
            return await apiClient.GetOrderAsync(knownOrderId, cancellationToken);
        }

        if (GetText(data, "reference_id") is { } referenceId)
        {
            var orders = await apiClient.GetOrdersByReferenceIdsAsync([referenceId], cancellationToken);
            var match = orders.Data?.FirstOrDefault(x => string.Equals(x.ReferenceId, referenceId, StringComparison.OrdinalIgnoreCase));
            return new ShipBobApiResult<ShipBobOrderResponse>
            {
                Success = match != null,
                Data = match,
                Error = match != null ? null : orders.Error ?? new ShipBobApiError { StatusCode = 404, Message = "Order not found" }
            };
        }

        var parcelId = (parcel is { } onlyParcel ? GetId(onlyParcel, "id") : null) ?? id;
        if (parcelId == null)
        {
            return null;
        }

        var shipment = await apiClient.GetShipmentAsync(parcelId.Value, cancellationToken);
        return shipment.Data?.OrderId is { } parcelOrderId
            ? await apiClient.GetOrderAsync(parcelOrderId, cancellationToken)
            : new ShipBobApiResult<ShipBobOrderResponse>
            {
                Success = false,
                Error = shipment.Error ?? new ShipBobApiError { Message = "ShipBob returned the shipment without its order" }
            };
    }

    private static JsonElement? GetObject(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? GetText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? FirstText(value.ToString())
            : null;

    private static int? GetId(JsonElement element, string name) =>
        int.TryParse(GetText(element, name), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    /// <summary>
    /// Maps a simulator payload without asking ShipBob, as if the order had only the parcel in the payload.
    /// </summary>
    private static FulfilmentWebhookResult MapSimulatedWebhook(string body, string? topic, string eventType)
    {
        var data = JsonSerializer.Deserialize<ShipBobWebhookPayload>(body, JsonOptions)?.Data;
        if (data == null)
        {
            return FailedWebhook("Invalid webhook payload");
        }

        var providerReference = FirstText(
            data.OrderId?.ToString(CultureInfo.InvariantCulture),
            data.ReferenceId,
            data.Id?.ToString(CultureInfo.InvariantCulture));
        if (providerReference == null)
        {
            return FailedWebhook("Missing order reference in webhook");
        }

        var parcels = (data.Shipment == null ? [] : new[] { data.Shipment })
            .Concat(data.Shipments ?? [])
            .Select(s => new ShipBobShipment
            {
                Id = s.Id,
                OrderId = s.OrderId,
                Status = s.Status ?? data.Status ?? eventType,
                StatusDetails = s.StatusDetails,
                Tracking = s.Tracking,
                Products = s.Products,
                ActualFulfillmentDate = s.ActualFulfillmentDate,
                LastUpdatedAt = s.LastUpdatedAt ?? data.UpdatedDate
            })
            .ToList();
        var order = new ShipBobOrderResponse
        {
            ReferenceId = data.ReferenceId,
            Status = data.Status ?? eventType,
            Shipments = parcels
        };
        var status = ShipBobOrderMapper.MapStatus(order, providerReference);

        // A cancelled parcel says nothing about the rest of the order, which the simulator does not know.
        var isParcelCancellation = ShipBobStatusMapper.MapWebhookTopic(topic) == "cancelled";

        return new FulfilmentWebhookResult
        {
            Success = true,
            EventType = eventType,
            StatusUpdates = isParcelCancellation
                ? []
                : [status with { ErrorMessage = FirstText(data.Exception?.Message, status.ErrorMessage) }],
            ShipmentUpdates = ShipBobOrderMapper.MapShipmentsTogether(order, providerReference)
        };
    }

    /// <inheritdoc />
    public override ValueTask<IReadOnlyList<FulfilmentWebhookEventTemplate>> GetWebhookEventTemplatesAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FulfilmentWebhookEventTemplate> templates =
        [
            new() { EventType = "order.shipped", DisplayName = "Order Shipped", Description = "A parcel left ShipBob. Its shipment and tracking are added to the order." },
            new() { EventType = "order.delivered", DisplayName = "Order Delivered", Description = "The order was delivered and is completed." },
            new() { EventType = "order.shipment.delivered", DisplayName = "Shipment Delivered", Description = "A parcel was delivered. The order is completed when all of its parcels are." },
            new() { EventType = "order.shipment.cancelled", DisplayName = "Shipment Cancelled", Description = "One parcel was cancelled. Only that shipment is cancelled; the order keeps its status." },
            new() { EventType = "order.shipment.exception", DisplayName = "Shipment Exception", Description = "A parcel cannot be fulfilled and the order is placed on hold." },
            new() { EventType = "order.shipment.on_hold", DisplayName = "Shipment On Hold", Description = "A parcel was placed on hold at ShipBob and so was the order." }
        ];

        return ValueTask.FromResult(templates);
    }

    /// <inheritdoc />
    public override ValueTask<(string Payload, IDictionary<string, string> Headers)> GenerateTestWebhookPayloadAsync(
        GenerateFulfilmentWebhookPayloadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(request.CustomPayload))
        {
            var customHeaders = new Dictionary<string, string>
            {
                [TopicHeader] = request.EventType,
                [SimulatedHeader] = "true"
            };
            return ValueTask.FromResult((request.CustomPayload, (IDictionary<string, string>)customHeaders));
        }

        var topic = request.EventType.Trim();
        var messageId = $"msg_test_{Guid.NewGuid():N}";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var providerReference = string.IsNullOrWhiteSpace(request.ProviderReference)
            ? $"TEST-{Guid.NewGuid():N}"[..12]
            : request.ProviderReference;
        var simulatedOrderId = int.TryParse(providerReference, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOrderId)
            ? parsedOrderId
            : (int?)null;
        var providerShipmentId = int.TryParse(request.ProviderShipmentId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedShipmentId)
            ? parsedShipmentId
            : 10001;
        var shippedDate = request.ShippedDate ?? DateTime.UtcNow;
        var trackingNumber = string.IsNullOrWhiteSpace(request.TrackingNumber)
            ? $"TRACK-{Guid.NewGuid():N}"[..16]
            : request.TrackingNumber;
        var carrier = string.IsNullOrWhiteSpace(request.Carrier) ? "UPS" : request.Carrier;
        var mappedStatus = ShipBobStatusMapper.MapWebhookTopic(topic) switch
        {
            "cancelled" => "cancelled",
            "delivered" => "delivered",
            "exception" => "exception",
            "on_hold" => "on_hold",
            _ => "shipped"
        };

        var payload = JsonSerializer.Serialize(new
        {
            topic,
            data = new
            {
                id = providerShipmentId,
                order_id = simulatedOrderId,
                reference_id = providerReference,
                status = mappedStatus,
                updated_date = DateTime.UtcNow,
                shipment = new
                {
                    id = providerShipmentId,
                    status = mappedStatus,
                    tracking = new
                    {
                        tracking_number = trackingNumber,
                        tracking_url = $"https://tracking.example.com/{trackingNumber}",
                        carrier,
                        shipping_date = shippedDate
                    },
                    products = new[]
                    {
                        new
                        {
                            sku = "TEST-SKU-001",
                            quantity = 1
                        }
                    }
                }
            }
        }, JsonOptions);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TopicHeader] = topic,
            [SimulatedHeader] = "true",
            [ShipBobWebhookValidator.MessageIdHeader] = messageId,
            [ShipBobWebhookValidator.TimestampHeader] = timestamp.ToString(CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrWhiteSpace(_settings?.WebhookSecret))
        {
            var signature = ShipBobWebhookSignature.Compute(
                messageId,
                timestamp.ToString(CultureInfo.InvariantCulture),
                payload,
                ShipBobWebhookSignature.GetKeys(_settings.WebhookSecret)[0]);
            headers[ShipBobWebhookValidator.SignatureHeader] = $"v1,{Convert.ToBase64String(signature)}";
        }
        else
        {
            headers[ShipBobWebhookValidator.SignatureHeader] = "v1,test";
        }

        return ValueTask.FromResult((payload, (IDictionary<string, string>)headers));
    }

    #endregion

    #region Polling

    /// <inheritdoc />
    public override async Task<IReadOnlyList<FulfilmentStatusUpdate>> PollOrderStatusAsync(
        IEnumerable<string> providerReferences,
        CancellationToken cancellationToken = default)
    {
        if (_apiClient == null || _settings == null || !_settings.IsValid)
        {
            _logger.LogWarning("Cannot poll ShipBob: provider not configured");
            return [];
        }

        var updates = new List<FulfilmentStatusUpdate>();
        var references = providerReferences
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (references.Count == 0)
        {
            return updates;
        }

        try
        {
            // Merchello stores ShipBob's own order ID. Anything else is a reference ID.
            var orderIds = new List<int>();
            var referenceIds = new List<string>();
            foreach (var providerReference in references)
            {
                if (int.TryParse(providerReference, NumberStyles.Integer, CultureInfo.InvariantCulture, out var orderId))
                {
                    orderIds.Add(orderId);
                }
                else
                {
                    referenceIds.Add(providerReference);
                }
            }

            if (orderIds.Count > 0)
            {
                var byId = await _apiClient.GetOrdersByIdsAsync(orderIds, cancellationToken);
                if (!byId.Success)
                {
                    _logger.LogWarning("Failed to poll ShipBob orders by ID: {Error}", byId.ErrorMessage);
                }

                foreach (var order in byId.Data ?? [])
                {
                    updates.Add(ShipBobOrderMapper.MapStatus(order, order.Id.ToString(CultureInfo.InvariantCulture)));
                }
            }

            if (referenceIds.Count > 0)
            {
                var byReference = await _apiClient.GetOrdersByReferenceIdsAsync(referenceIds, cancellationToken);
                if (!byReference.Success)
                {
                    _logger.LogWarning("Failed to poll ShipBob orders by reference IDs: {Error}", byReference.ErrorMessage);
                }

                foreach (var order in byReference.Data ?? [])
                {
                    updates.Add(ShipBobOrderMapper.MapStatus(
                        order,
                        order.ReferenceId ?? order.Id.ToString(CultureInfo.InvariantCulture)));
                }
            }

            _logger.LogDebug("Polled {Count} orders from ShipBob", updates.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error polling ShipBob order status");
        }

        return updates;
    }

    #endregion

    #region Product Sync

    /// <inheritdoc />
    public override async Task<FulfilmentSyncResult> SyncProductsAsync(
        IEnumerable<FulfilmentProduct> products,
        CancellationToken cancellationToken = default)
    {
        if (_apiClient == null || _settings == null || !_settings.IsValid)
        {
            return new FulfilmentSyncResult
            {
                Success = false,
                Errors = ["ShipBob provider not configured"]
            };
        }

        var productList = products.ToList();
        var processed = 0;
        var succeeded = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var product in productList)
        {
            processed++;
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var lookup = await _apiClient.GetProductsBySkusAsync([product.Sku], cancellationToken);
                if (!lookup.Success)
                {
                    // Not knowing is not the same as not there: creating it could duplicate the product.
                    failed++;
                    errors.Add($"{product.Sku}: {lookup.ErrorMessage}");
                    continue;
                }

                // ShipBob's filter can return products whose SKU only looks similar.
                var (existing, variant) = (lookup.Data ?? [])
                    .SelectMany(p => (p.Variants ?? []).Select(v => (Product: p, Variant: v)))
                    .FirstOrDefault(x => string.Equals(x.Variant.Sku?.Trim(), product.Sku.Trim(), StringComparison.OrdinalIgnoreCase));

                var result = existing == null
                    ? await _apiClient.CreateProductAsync(MapToNewProduct(product), cancellationToken)
                    : await _apiClient.UpdateProductAsync(existing.Id, MapToProductUpdate(product, existing, variant), cancellationToken);

                if (result.Success)
                {
                    succeeded++;
                    _logger.LogDebug("Synced product {Sku} to ShipBob", product.Sku);
                }
                else
                {
                    failed++;
                    errors.Add($"{product.Sku}: {result.ErrorMessage}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{product.Sku}: {ex.Message}");
                _logger.LogError(ex, "Error syncing product {Sku} to ShipBob", product.Sku);
            }
        }

        _logger.LogInformation("ShipBob product sync complete: {Processed} processed, {Succeeded} succeeded, {Failed} failed",
            processed, succeeded, failed);

        return new FulfilmentSyncResult
        {
            Success = failed == 0,
            ItemsProcessed = processed,
            ItemsSucceeded = succeeded,
            ItemsFailed = failed,
            Errors = errors
        };
    }

    private static ShipBobProductRequest MapToNewProduct(FulfilmentProduct product) => new()
    {
        Name = product.Name,
        Variants =
        [
            new ShipBobProductVariantRequest
            {
                Sku = product.Sku,
                Name = product.Name,
                Barcodes = string.IsNullOrWhiteSpace(product.Barcode) ? null : [new ShipBobBarcode { Value = product.Barcode }]
            }
        ]
    };

    private static ShipBobProductRequest MapToProductUpdate(
        FulfilmentProduct product,
        ShipBobProductResponse existing,
        ShipBobVariant variant)
    {
        // The list replaces the one at ShipBob, so barcodes added there are sent back with ours.
        var barcodes = variant.Barcodes?.Select(b => b.Value).Where(value => !string.IsNullOrWhiteSpace(value)).ToList() ?? [];
        var isNewBarcode = !string.IsNullOrWhiteSpace(product.Barcode) &&
                           !barcodes.Contains(product.Barcode, StringComparer.OrdinalIgnoreCase);

        return new ShipBobProductRequest
        {
            // A product with several variants keeps its own name; ours is the name of one variant.
            Name = existing.Variants is { Count: > 1 } && !string.IsNullOrWhiteSpace(existing.Name) ? existing.Name : product.Name,
            Variants =
            [
                new ShipBobProductVariantRequest
                {
                    Id = variant.Id,
                    Name = product.Name,
                    Barcodes = isNewBarcode
                        ? [.. barcodes.Append(product.Barcode).Select(value => new ShipBobBarcode { Value = value })]
                        : null
                }
            ]
        };
    }

    #endregion

    #region Inventory Sync

    /// <inheritdoc />
    public override async Task<IReadOnlyList<FulfilmentInventoryLevel>> GetInventoryLevelsAsync(
        CancellationToken cancellationToken = default)
    {
        if (_apiClient == null || _settings == null || !_settings.IsValid)
        {
            _logger.LogWarning("Cannot get ShipBob inventory: provider not configured");
            return [];
        }

        try
        {
            var result = await _apiClient.GetInventoryLevelsAsync(cancellationToken: cancellationToken);

            if (!result.Success || result.Data == null)
            {
                _logger.LogWarning("Failed to get ShipBob inventory: {Error}", result.ErrorMessage);
                return [];
            }

            var levels = new List<FulfilmentInventoryLevel>();

            foreach (var item in result.Data)
            {
                // If there are fulfillment center quantities, create one level per center
                if (item.FulfillmentCenterQuantities?.Count > 0)
                {
                    foreach (var fcQuantity in item.FulfillmentCenterQuantities)
                    {
                        levels.Add(new FulfilmentInventoryLevel
                        {
                            Sku = item.Sku ?? item.Name ?? item.Id.ToString(),
                            WarehouseCode = fcQuantity.Name ?? fcQuantity.Id.ToString(),
                            AvailableQuantity = fcQuantity.FulfillableQuantity,
                            ReservedQuantity = fcQuantity.CommittedQuantity,
                            IncomingQuantity = fcQuantity.AwaitingQuantity,
                            LastUpdated = DateTime.UtcNow
                        });
                    }
                }
                else
                {
                    // Total quantities only
                    levels.Add(new FulfilmentInventoryLevel
                    {
                        Sku = item.Sku ?? item.Name ?? item.Id.ToString(),
                        AvailableQuantity = item.TotalFulfillableQuantity,
                        ReservedQuantity = item.TotalCommittedQuantity,
                        IncomingQuantity = item.TotalAwaitingQuantity,
                        LastUpdated = DateTime.UtcNow
                    });
                }
            }

            _logger.LogDebug("Retrieved {Count} inventory levels from ShipBob", levels.Count);
            return levels;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting ShipBob inventory levels");
            return [];
        }
    }

    #endregion

    #region IDisposable

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _apiClient?.Dispose();
        _disposed = true;
    }

    #endregion
}
