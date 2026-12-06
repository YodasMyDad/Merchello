# Creating Custom Fulfilment Providers

Fulfilment providers connect Merchello to 3PLs and warehouse systems for post-order execution: submitting orders, cancelling, receiving shipment/status updates, and syncing products and inventory. Extend [`FulfilmentProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs) and implement `Metadata` plus the operations your 3PL supports.

!!! note "Fulfilment vs Shipping"
    [Shipping providers](creating-shipping-providers.md) quote checkout rates; fulfilment providers submit orders and track shipments after checkout. Never mix carrier quoting into fulfilment providers.

## Minimal Example

```csharp
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Shared.Providers;

public class AcmeFulfilmentProvider(IHttpClientFactory httpClientFactory) : FulfilmentProviderBase
{
    private readonly HttpClient _httpClient = httpClientFactory.CreateClient();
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
            var response = await _httpClient.PostAsJsonAsync("https://api.acme-wms.com/orders", MapToApiOrder(request), cancellationToken);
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
}
```

`FulfilmentProviderConfiguration` inherits `ProviderConfiguration` (with `SettingsJson` and `InventorySyncMode`: `Full` or `Delta`); deserialize `configuration.SettingsJson` in `ConfigureAsync()`.

## Metadata Flags and Order Request

### `FulfilmentProviderMetadata`

| Property | Purpose |
|---|---|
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

    var res = await _httpClient.GetAsync("https://api.acme-wms.com/ping", ct);
    return res.IsSuccessStatusCode
        ? FulfilmentConnectionTestResult.Succeeded(accountName: "Acme Production", providerVersion: "v2")
        : FulfilmentConnectionTestResult.Failed($"API returned {res.StatusCode}");
}

public override async Task<FulfilmentCancelResult> CancelOrderAsync(string providerReference, CancellationToken ct = default)
{
    var res = await _httpClient.DeleteAsync($"https://api.acme-wms.com/orders/{providerReference}", ct);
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
    var updates = new List<FulfilmentStatusUpdate>();
    foreach (var reference in providerReferences)
    {
        var order = await _httpClient.GetFromJsonAsync<ApiOrder>($"https://api.acme-wms.com/orders/{reference}", ct);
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
    int processed = 0, succeeded = 0, failed = 0;
    var errors = new List<string>();

    foreach (var product in products)
    {
        processed++;
        try
        {
            var res = await _httpClient.PutAsJsonAsync($"https://api.acme-wms.com/products/{product.Sku}", product, ct);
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
    var items = await _httpClient.GetFromJsonAsync<List<ApiInventoryItem>>("https://api.acme-wms.com/inventory", ct) ?? [];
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
|---|---|
| `OnPaid` | Auto-submitted from the payment-created flow once the invoice is paid |
| `ExplicitRelease` | Staff manually release paid orders via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release` |

`ExplicitRelease` is Supplier Direct-specific — dynamic 3PL providers (like ShipBob) follow `OnPaid` submission (with `FulfilmentRetryJob` retries) and webhook/polling status updates.

Use **constructor injection only** (see [Extension Manager](extension-manager.md)). Configure providers under **Merchello > Providers > Fulfilment**.

## Built-in Providers for Reference

| Provider | Source | Notes |
|---|---|---|
| ShipBob | [ShipBobFulfilmentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobFulfilmentProvider.cs) | Full REST API with webhooks, polling, product sync, and inventory sync |
| Supplier Direct | [SupplierDirectFulfilmentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectFulfilmentProvider.cs) | Email and FTP/SFTP CSV submission; supports `OnPaid` and `ExplicitRelease` |

Contracts: [IFulfilmentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) · [FulfilmentProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs) · [FulfilmentProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderMetadata.cs)
