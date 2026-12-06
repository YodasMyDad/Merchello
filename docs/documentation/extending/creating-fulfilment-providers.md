---
description: Build a custom Merchello 3PL fulfilment provider extending FulfilmentProviderBase, follow the post-order lifecycle, avoid HttpClient caching anti-patterns, and handle webhooks safely.
---

# Creating Custom Fulfilment Providers

Fulfilment providers connect Merchello to 3PLs and warehouse systems for post-order execution: submitting orders, cancelling, receiving shipment/status updates, and syncing products and inventory. Extend [`FulfilmentProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs) and implement `Metadata` plus the operations your 3PL supports.

!!! note "Advanced Store Mode & Warehouse Assignment Required"
    Fulfilment providers require **Advanced Store Mode** (see [Store Settings & Modes](../store-configuration/store-settings.md)) and must be explicitly assigned to a [Warehouse](../store-configuration/warehouses.md) (or set as a supplier's default fulfilment provider) before paid orders will be submitted to them.

!!! note "Fulfilment vs Shipping"
    [Shipping providers](creating-shipping-providers.md) quote checkout rates; fulfilment providers submit orders and track shipments after checkout. Never mix carrier rate quoting into fulfilment providers.

## Post-Order Fulfilment Lifecycle

Once an invoice is fully paid, Merchello drives fulfilment automatically:

```text
1. Payment recorded -> PaymentCreatedNotification
2. FulfilmentOrderSubmissionHandler (priority 1800) checks invoice payment status == Paid
3. Resolves the order's Warehouse -> FulfilmentProviderConfiguration -> IFulfilmentProvider
4. Calls SubmitOrderAsync(FulfilmentOrderRequest)
     -> Succeeded: stores ProviderReference, publishes FulfilmentSubmittedNotification
          -> If Metadata.CreatesShipmentOnSubmission == true:
               FulfilmentAutoShipmentHandler (priority 1900) creates a Preparing shipment
     -> Failed: queues retry via FulfilmentRetryJob (backoff delays from Merchello:Fulfilment)
5. Tracking & Status Updates
     -> Inbound webhooks: POST /umbraco/merchello/webhooks/fulfilment/{providerKey}
        (ValidateWebhookAsync -> TryLogWebhookAsync dedup -> ProcessWebhookAsync)
     -> Polling (when Metadata.SupportsPolling == true):
        FulfilmentPollingJob calls PollOrderStatusAsync() on interval
```

## Minimal Example

Always create an `HttpClient` per request via `IHttpClientFactory` and attach authentication headers on the `HttpRequestMessage` — **never** cache `httpClientFactory.CreateClient()` in a field on a long-lived provider instance.

```csharp
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Shared.Providers;

public class AcmeFulfilmentProvider(IHttpClientFactory httpClientFactory) : FulfilmentProviderBase
{
    private const string HttpClientName = "AcmeWms";
    private string? _apiKey;
    private string? _webhookSecret;

    public override FulfilmentProviderMetadata Metadata => new()
    {
        Key = "acme-wms", // Unique, immutable
        DisplayName = "Acme WMS",
        Description = "Fulfilment via Acme Warehouse Management System",
        Icon = "icon-box",
        SupportsOrderSubmission = true,
        SupportsOrderCancellation = true,
        SupportsWebhooks = false,
        SupportsPolling = true,
        SupportsProductSync = false,
        SupportsInventorySync = true,
        CreatesShipmentOnSubmission = true, // Auto-creates Preparing shipment on submit
        ApiStyle = FulfilmentApiStyle.Rest  // Rest, GraphQL, or Sftp
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default) => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
    [
        new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
        new() { Key = "webhookSecret", Label = "Webhook Secret", FieldType = ConfigurationFieldType.Password, IsRequired = false, IsSensitive = true }
    ]);

    public override async ValueTask ConfigureAsync(
        FulfilmentProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);
        var settings = string.IsNullOrWhiteSpace(configuration?.SettingsJson)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(configuration.SettingsJson);
        _apiKey = settings?.GetValueOrDefault("apiKey");
        _webhookSecret = settings?.GetValueOrDefault("webhookSecret");
    }

    public override async Task<FulfilmentOrderResult> SubmitOrderAsync(
        FulfilmentOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var httpRequest = CreateRequest(HttpMethod.Post, "https://api.acme-wms.com/orders");
            httpRequest.Content = JsonContent.Create(MapToApiOrder(request));

            using var response = await client.SendAsync(httpRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return FulfilmentOrderResult.Failed($"3PL rejected order: {await response.Content.ReadAsStringAsync(cancellationToken)}");

            var created = await response.Content.ReadFromJsonAsync<ApiOrderResponse>(cancellationToken);
            return FulfilmentOrderResult.Succeeded(created!.ExternalOrderId);
        }
        catch (Exception ex)
        {
            return FulfilmentOrderResult.Failed($"Failed to submit order: {ex.Message}");
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        return req;
    }
}
```

`FulfilmentProviderConfiguration` inherits `ProviderConfiguration` (with `SettingsJson` and `InventorySyncMode`: `Full` or `Delta`); deserialize `configuration.SettingsJson` in `ConfigureAsync()`.

!!! warning "Do Not Cache `HttpClient` in Provider Fields"
    Provider instances are cached across requests by `FulfilmentProviderManager`. Storing `httpClientFactory.CreateClient()` in a private field defeats `IHttpClientFactory` DNS rotation and handler pooling, and mutating `DefaultRequestHeaders` causes race conditions. Always call `httpClientFactory.CreateClient(...)` per operation and attach per-request `Authorization` headers to `HttpRequestMessage`.

## Metadata Flags and Order Request

### `FulfilmentProviderMetadata`

| Property | Purpose |
| --- | --- |
| `Key` *(required)* / `DisplayName` *(required)* | Immutable key (also used in webhook route) and backoffice name |
| `Icon` / `IconSvg` / `Description` / `SetupInstructions` | UI branding (`IconSvg` overrides `Icon`) and Markdown instructions |
| `SupportsOrderSubmission`, `SupportsOrderCancellation` | Order lifecycle capabilities (only enable what you implement) |
| `SupportsWebhooks`, `SupportsPolling` | Inbound update mechanisms (`FulfilmentPollingJob` polls when `SupportsPolling = true`) |
| `SupportsProductSync`, `SupportsInventorySync` | Catalog push and stock pull capabilities |
| `CreatesShipmentOnSubmission` | `true` auto-creates a `Preparing` shipment via `FulfilmentAutoShipmentHandler`; set `false` when shipments arrive via webhooks (e.g., ShipBob) |
| `ApiStyle` | `FulfilmentApiStyle.Rest` (default), `GraphQL`, or `Sftp` |

### `FulfilmentOrderRequest` Properties

`OrderId`, `OrderNumber`, `LineItems` (`IReadOnlyList<FulfilmentLineItem>`), `ShippingAddress` (`FulfilmentAddress`), `BillingAddress`, `CustomerEmail`, `CustomerPhone`, `ShippingServiceCode`, `RequestedDeliveryDate`, `InternalNotes`, `ExtendedData`.

## Implementing Optional Operations

### Connection Test & Order Cancellation

```csharp
public override async Task<FulfilmentConnectionTestResult> TestConnectionAsync(CancellationToken ct = default)
{
    if (string.IsNullOrEmpty(_apiKey))
        return FulfilmentConnectionTestResult.Failed("API key is required");

    var client = httpClientFactory.CreateClient(HttpClientName);
    using var req = CreateRequest(HttpMethod.Get, "https://api.acme-wms.com/ping");
    using var res = await client.SendAsync(req, ct);
    return res.IsSuccessStatusCode
        ? FulfilmentConnectionTestResult.Succeeded(accountName: "Acme Production", providerVersion: "v2")
        : FulfilmentConnectionTestResult.Failed($"API returned {res.StatusCode}");
}

public override async Task<FulfilmentCancelResult> CancelOrderAsync(string providerReference, CancellationToken ct = default)
{
    var client = httpClientFactory.CreateClient(HttpClientName);
    using var req = CreateRequest(HttpMethod.Delete, $"https://api.acme-wms.com/orders/{providerReference}");
    using var res = await client.SendAsync(req, ct);
    return res.IsSuccessStatusCode
        ? FulfilmentCancelResult.Succeeded()
        : FulfilmentCancelResult.Failed("3PL could not cancel the order");
}
```

### Webhooks

Inbound webhooks arrive at `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` ([`FulfilmentWebhookController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/FulfilmentWebhookController.cs)). The controller enables request buffering, calls `ValidateWebhookAsync()`, enforces atomic deduplication via `IFulfilmentService.TryLogWebhookAsync()` (using `webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or a SHA-256 payload hash), and then calls `ProcessWebhookAsync()`.

```csharp
public override async Task<bool> ValidateWebhookAsync(HttpRequest request, CancellationToken ct = default)
{
    request.Body.Position = 0;
    using var reader = new StreamReader(request.Body, leaveOpen: true);
    var body = await reader.ReadToEndAsync(ct);
    request.Body.Position = 0;

    var signature = request.Headers["X-Webhook-Signature"].FirstOrDefault();
    return VerifyHmac(body, signature, _webhookSecret);
}

public override async Task<FulfilmentWebhookResult> ProcessWebhookAsync(HttpRequest request, CancellationToken ct = default)
{
    request.Body.Position = 0;
    var payload = await request.Body.ReadFromJsonAsync<WebhookPayload>(ct);
    if (payload is null)
        return new FulfilmentWebhookResult { Success = false, ErrorMessage = "Invalid payload" };

    return new FulfilmentWebhookResult
    {
        Success = true,
        EventType = payload.EventType,
        StatusUpdates =
        [
            new FulfilmentStatusUpdate
            {
                ProviderReference = payload.OrderId,
                ProviderStatus = payload.Status,
                MappedStatus = MapOrderStatus(payload.Status)
            }
        ],
        ShipmentUpdates = payload.Shipment is null ? [] :
        [
            new FulfilmentShipmentUpdate
            {
                ProviderReference = payload.OrderId,
                ProviderShipmentId = payload.Shipment.Id,
                TrackingNumber = payload.Shipment.TrackingNumber,
                TrackingUrl = payload.Shipment.TrackingUrl,
                Carrier = payload.Shipment.Carrier,
                ShippedDate = payload.Shipment.ShippedAt
            }
        ]
    };
}
```

Optionally override `GetWebhookEventTemplatesAsync()` and `GenerateTestWebhookPayloadAsync()` to enable backoffice webhook simulation.

### Status Polling, Product Sync, and Inventory Sync

```csharp
public override async Task<IReadOnlyList<FulfilmentStatusUpdate>> PollOrderStatusAsync(
    IEnumerable<string> providerReferences, CancellationToken ct = default)
{
    var client = httpClientFactory.CreateClient(HttpClientName);
    var updates = new List<FulfilmentStatusUpdate>();

    foreach (var reference in providerReferences)
    {
        using var req = CreateRequest(HttpMethod.Get, $"https://api.acme-wms.com/orders/{reference}");
        using var res = await client.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) continue;

        var order = await res.Content.ReadFromJsonAsync<ApiOrder>(ct);
        if (order is null) continue;

        updates.Add(new FulfilmentStatusUpdate
        {
            ProviderReference = reference,
            ProviderStatus = order.Status,
            MappedStatus = MapOrderStatus(order.Status),
            StatusDate = order.UpdatedAt
        });
    }
    return updates;
}

public override async Task<FulfilmentSyncResult> SyncProductsAsync(
    IEnumerable<FulfilmentProduct> products, CancellationToken ct = default)
{
    var client = httpClientFactory.CreateClient(HttpClientName);
    int processed = 0, succeeded = 0, failed = 0;
    var errors = new List<string>();

    foreach (var product in products)
    {
        processed++;
        try
        {
            using var req = CreateRequest(HttpMethod.Put, $"https://api.acme-wms.com/products/{product.Sku}");
            req.Content = JsonContent.Create(product);
            using var res = await client.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            succeeded++;
        }
        catch (Exception ex)
        {
            failed++;
            errors.Add($"Failed to sync {product.Sku}: {ex.Message}");
        }
    }

    return new FulfilmentSyncResult
    {
        Success = failed == 0,
        ItemsProcessed = processed,
        ItemsSucceeded = succeeded,
        ItemsFailed = failed,
        Errors = errors
    };
}

public override async Task<IReadOnlyList<FulfilmentInventoryLevel>> GetInventoryLevelsAsync(CancellationToken ct = default)
{
    var client = httpClientFactory.CreateClient(HttpClientName);
    using var req = CreateRequest(HttpMethod.Get, "https://api.acme-wms.com/inventory");
    using var res = await client.SendAsync(req, ct);
    res.EnsureSuccessStatusCode();

    var items = await res.Content.ReadFromJsonAsync<List<ApiInventoryItem>>(ct) ?? [];
    return items.Select(i => new FulfilmentInventoryLevel
    {
        Sku = i.Sku,
        WarehouseCode = i.WarehouseCode,
        AvailableQuantity = i.Available,
        ReservedQuantity = i.Reserved,
        IncomingQuantity = i.Incoming,
        LastUpdated = DateTime.UtcNow
    }).ToList();
}
```

## Submission Trigger Policies & DI

[`SupplierDirectSubmissionTrigger`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectSubmissionTrigger.cs) controls Supplier Direct release behavior:

| Policy | Behavior |
| --- | --- |
| `OnPaid` | Auto-submitted from the payment-created flow once the invoice is paid |
| `ExplicitRelease` | Staff manually release paid orders via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release` |

`ExplicitRelease` is Supplier Direct-specific — dynamic 3PL providers (like ShipBob) follow `OnPaid` submission (with `FulfilmentRetryJob` retries) and webhook/polling status updates.

Use **constructor injection only** (see [Extension Manager](extension-manager.md)). Configure providers under **Merchello > Providers > Fulfilment** and assign them to a warehouse under **Merchello > Warehouses**.

## Common Mistakes to Avoid

- **Setting `CreatesShipmentOnSubmission = true` when webhooks also emit `ShipmentUpdates`:** This creates **duplicate shipments** on the same order (one auto-created `Preparing` shipment on submission plus another when the 3PL webhook arrives). Set `CreatesShipmentOnSubmission = false` whenever your 3PL sends shipment webhooks.
- **Forgetting `request.Body.Position = 0` in `ValidateWebhookAsync()` / `ProcessWebhookAsync()`:** If `ValidateWebhookAsync` reads `request.Body` without resetting `Position = 0` (or closes the stream without `leaveOpen: true`), `ProcessWebhookAsync` reads an empty body and fails.
- **Throwing unhandled exceptions from `SubmitOrderAsync()` instead of returning `FulfilmentOrderResult.Failed(...)`:** Always catch transport/API errors and return `FulfilmentOrderResult.Failed(message)` so `FulfilmentSubmissionService` cleanly logs the failure and schedules retries via `FulfilmentRetryJob`.
- **Caching `HttpClient` in a field:** Call `httpClientFactory.CreateClient(...)` per request and attach `Authorization` per `HttpRequestMessage`.
- **Mixing shipping rate quoting into fulfilment:** Keep checkout shipping quotes in an [`IShippingProvider`](creating-shipping-providers.md).
- **Forgetting warehouse assignment or Advanced Mode:** A configured and enabled fulfilment provider will never receive orders until the store is in Advanced Mode and the provider is assigned to the fulfilling warehouse.

## Built-in Providers for Reference

| Provider | Source | Notes |
| --- | --- | --- |
| ShipBob | [ShipBobFulfilmentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobFulfilmentProvider.cs) | Full REST API with webhooks, polling, product sync, and inventory sync |
| Supplier Direct | [SupplierDirectFulfilmentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectFulfilmentProvider.cs) | Email and FTP/SFTP CSV submission; supports `OnPaid` and `ExplicitRelease` |

Contracts: [IFulfilmentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) · [FulfilmentProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs) · [FulfilmentProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderMetadata.cs)

## Related Guides

- [Extension Manager](extension-manager.md)
- [Fulfilment Overview](../fulfilment/fulfilment-overview.md)
- [Store Settings & Modes](../store-configuration/store-settings.md)
- [Background Jobs](../background-jobs/background-jobs.md)
