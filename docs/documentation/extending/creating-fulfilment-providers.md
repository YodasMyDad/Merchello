---
description: Build a custom Merchello 3PL fulfilment provider extending FulfilmentProviderBase, follow the post-order lifecycle, avoid HttpClient caching anti-patterns, and handle webhooks safely.
---

# Creating Custom Fulfilment Providers

Fulfilment providers connect Merchello to 3PLs and WMS platforms for post-order execution (submitting/cancelling orders, shipment/status updates, product & inventory sync). Extend [`FulfilmentProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs) and implement `Metadata` plus the operations your 3PL supports. Discovery, `pluginAssemblies`, and DI follow [Extension Manager](extension-manager.md).

!!! note "Prerequisites, Click & Collect & Boundary"
    - Fulfilment providers require **Advanced Store Mode** ([Store Settings](../store-configuration/store-settings.md)) and explicit assignment to a [Warehouse](../store-configuration/warehouses.md) (or supplier default).
    - **Click & Collect 3PL Exclusion:** Orders with `Order.FulfillmentType == ShipmentType.LocalPickup` are fulfilled in-store and are automatically excluded from 3PL submission, retries, and status polling across `FulfilmentOrderSubmissionHandler`, `FulfilmentSubmissionService`, and `FulfilmentService` so external warehouses never ship local pickup orders.
    - Never mix checkout carrier rate quoting into fulfilment — keep quoting in [Shipping Providers](creating-shipping-providers.md).

## Post-Order Lifecycle

```text
1. Payment recorded -> PaymentCreatedNotification -> FulfilmentOrderSubmissionHandler (1800) checks Paid
2. Resolves Warehouse -> FulfilmentProviderConfiguration -> IFulfilmentProvider -> SubmitOrderAsync(request)
     -> Succeeded: stores ProviderReference, publishes FulfilmentSubmittedNotification
          (if CreatesShipmentOnSubmission == true -> FulfilmentAutoShipmentHandler [1900] creates Preparing shipment)
     -> Failed: queues retry via FulfilmentRetryJob (backoff from Merchello:Fulfilment)
3. Updates:
     -> Webhooks: POST /umbraco/merchello/webhooks/fulfilment/{providerKey}[/{storeKey}]
        (ValidateWebhookAsync -> IFulfilmentService.TryLogWebhookAsync dedup -> ProcessWebhookAsync)
     -> Polling (SupportsPolling == true): FulfilmentPollingJob calls PollOrderStatusAsync()
```

## Minimal Skeleton

Always create `HttpClient` per operation via `IHttpClientFactory` and attach auth headers on `HttpRequestMessage` — **never** cache `httpClientFactory.CreateClient()` in a field on a cached provider instance (defeats DNS rotation/pooling and races on `DefaultRequestHeaders`).

```csharp
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Shared.Providers;

public class AcmeFulfilmentProvider(IHttpClientFactory httpClientFactory) : FulfilmentProviderBase
{
    private const string ClientName = "AcmeWms";
    private string? _apiKey, _webhookSecret;

    public override FulfilmentProviderMetadata Metadata => new()
    {
        Key = "acme-wms", DisplayName = "Acme WMS", Description = "Acme Warehouse Management System", Icon = "icon-box",
        SupportsOrderSubmission = true, SupportsOrderCancellation = true, SupportsWebhooks = false,
        SupportsPolling = true, SupportsProductSync = false, SupportsInventorySync = true,
        CreatesShipmentOnSubmission = true, ApiStyle = FulfilmentApiStyle.Rest // Rest, GraphQL, or Sftp
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken ct = default)
        => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
            new() { Key = "webhookSecret", Label = "Webhook Secret", FieldType = ConfigurationFieldType.Password, IsSensitive = true }
        ]);

    public override async ValueTask ConfigureAsync(FulfilmentProviderConfiguration? configuration, CancellationToken ct = default)
    {
        await base.ConfigureAsync(configuration, ct); // FulfilmentProviderConfiguration holds SettingsJson + InventorySyncMode (Full|Delta)
        var settings = string.IsNullOrWhiteSpace(configuration?.SettingsJson)
            ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(configuration.SettingsJson);
        _apiKey = settings?.GetValueOrDefault("apiKey");
        _webhookSecret = settings?.GetValueOrDefault("webhookSecret");
    }

    public override async Task<FulfilmentOrderResult> SubmitOrderAsync(FulfilmentOrderRequest request, CancellationToken ct = default)
    {
        try
        {
            var client = httpClientFactory.CreateClient(ClientName);
            using var req = CreateRequest(HttpMethod.Post, "https://api.acme-wms.com/orders");
            req.Content = JsonContent.Create(MapToApiOrder(request));
            using var res = await client.SendAsync(req, ct);
            if (res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return FulfilmentOrderResult.Refused($"3PL refused order: {(int)res.StatusCode}"); // certainly not received
            if (!res.IsSuccessStatusCode)
                return FulfilmentOrderResult.Failed($"3PL rejected order: {await res.Content.ReadAsStringAsync(ct)}");
            var created = await res.Content.ReadFromJsonAsync<ApiOrderResponse>(ct);
            return FulfilmentOrderResult.Succeeded(created!.ExternalOrderId);
        }
        catch (Exception ex) { return FulfilmentOrderResult.Unclear($"Submit failed: {ex.Message}"); } // it may have arrived
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(_apiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        return req;
    }
}
```

## Metadata & Request Contracts

| `FulfilmentProviderMetadata` Property | Purpose |
| --- | --- |
| `Key` / `DisplayName` *(required)* | Immutable key (used in webhook route) and Backoffice label |
| `Icon` / `IconSvg` / `Description` / `SetupInstructions` | UI branding (`IconSvg` overrides `Icon`) and Markdown guide |
| `SupportsOrderSubmission`, `SupportsOrderCancellation` | Order lifecycle capabilities |
| `SupportsWebhooks`, `SupportsPolling` | Inbound updates (`FulfilmentPollingJob` runs when `SupportsPolling = true`) |
| `SupportsProductSync`, `SupportsInventorySync` | Catalog push and stock pull |
| `CreatesShipmentOnSubmission` | `true` auto-creates a `Preparing` shipment; set **`false`** when shipments arrive via webhooks (e.g., ShipBob) |
| `ApiStyle` | `FulfilmentApiStyle.Rest` (default), `GraphQL`, or `Sftp` |

**`FulfilmentOrderRequest` properties:** `OrderId`, `OrderNumber`, `LineItems` (`IReadOnlyList<FulfilmentLineItem>`), `ShippingAddress` (`FulfilmentAddress`), `BillingAddress`, `CustomerEmail`, `CustomerPhone`, `ShippingServiceCode`, `RequestedDeliveryDate`, `InternalNotes`, `ExtendedData`.

## Optional Operations

| Operation | Method Signature & Return Contract |
| --- | --- |
| **Connection Test** | `TestConnectionAsync(ct)` → `FulfilmentConnectionTestResult.Succeeded(accountName, providerVersion)` / `.Failed(msg)` |
| **Cancellation** | `CancelOrderAsync(string providerReference, ct)` → `FulfilmentCancelResult.Succeeded()` / `.Failed(msg)` |
| **Status Polling** | `PollOrderStatusAsync(IEnumerable<string> providerReferences, ct)` → `IReadOnlyList<FulfilmentStatusUpdate>` (`ProviderReference`, `ProviderStatus`, `MappedStatus`, `StatusDate`) |
| **Product Sync** | `SyncProductsAsync(IEnumerable<FulfilmentProduct> products, ct)` → `FulfilmentSyncResult` (`Success`, `ItemsProcessed`, `ItemsSucceeded`, `ItemsFailed`, `Errors`) |
| **Inventory Sync** | `GetInventoryLevelsAsync(ct)` → `IReadOnlyList<FulfilmentInventoryLevel>` (`Sku`, `WarehouseCode`, `AvailableQuantity`, `ReservedQuantity`, `IncomingQuantity`, `LastUpdated`). Throw when the inventory cannot be read: the sync log then shows your message. An empty list counts as a successful sync |
| **Webhook Simulation** | `GetWebhookEventTemplatesAsync(ct)` & `GenerateTestWebhookPayloadAsync(parameters, ct)` (enables Backoffice Simulate Webhook) |

!!! tip "Protect orders at the current account"
    Set `FulfilmentProviderMetadata.AccountSettingKeys` to the keys of the settings that name the merchant's account (for ShipBob `ChannelId`), without secrets. Merchello then refuses to change them while open orders are at that account. A new token for the same account stays possible.

### Inbound Webhooks

[`FulfilmentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/FulfilmentWebhookController.cs) (`POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` or `/{providerKey}/{storeKey}`) requires an enabled provider, buffers the body, calls `ValidateWebhookAsync`, atomically deduplicates via `IFulfilmentService.TryLogWebhookAsync()` (`webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or SHA-256 payload hash), then calls `ProcessWebhookAsync`:

!!! warning "`ValidateWebhookAsync` Fails Closed by Default"
    `FulfilmentProviderBase.ValidateWebhookAsync` returns `false` by default (matching `PaymentProviderBase`). Any provider setting `SupportsWebhooks = true` **must** override `ValidateWebhookAsync` to verify the provider's cryptographic signature.

```csharp
public override async Task<bool> ValidateWebhookAsync(HttpRequest request, CancellationToken ct = default)
{
    request.Body.Position = 0;
    using var reader = new StreamReader(request.Body, leaveOpen: true);
    var body = await reader.ReadToEndAsync(ct);
    request.Body.Position = 0; // Required so ProcessWebhookAsync can re-read the body
    return VerifyHmac(body, request.Headers["X-Webhook-Signature"].FirstOrDefault(), _webhookSecret);
}

public override async Task<FulfilmentWebhookResult> ProcessWebhookAsync(HttpRequest request, CancellationToken ct = default)
{
    request.Body.Position = 0;
    var p = await request.Body.ReadFromJsonAsync<WebhookPayload>(ct);
    if (p is null) return new() { Success = false, ErrorMessage = "Invalid payload" };
    return new()
    {
        Success = true, EventType = p.EventType,
        StatusUpdates = [new() { ProviderReference = p.OrderId, ProviderStatus = p.Status, MappedStatus = MapOrderStatus(p.Status) }],
        ShipmentUpdates = p.Shipment is null ? [] : [new() {
            ProviderReference = p.OrderId, ProviderShipmentId = p.Shipment.Id,
            TrackingNumber = p.Shipment.TrackingNumber, TrackingUrl = p.Shipment.TrackingUrl,
            Carrier = p.Shipment.Carrier, ShippedDate = p.Shipment.ShippedAt }]
    };
}
```

## Submission Trigger Policies

[`SupplierDirectSubmissionTrigger`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectSubmissionTrigger.cs) controls Supplier Direct release (`OnPaid`: auto-submitted when paid; `ExplicitRelease`: staff release via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release`). Dynamic 3PL providers (e.g. ShipBob) use `OnPaid` + `FulfilmentRetryJob`. Configure under **Merchello > Providers > Fulfilment** and assign to a warehouse under **Merchello > Warehouses**.

## Common Mistakes to Avoid

- **`CreatesShipmentOnSubmission = true` + webhook `ShipmentUpdates`:** Creates duplicate shipments — set `false` if webhooks emit shipments.
- **Forgetting to override `ValidateWebhookAsync()` when `SupportsWebhooks = true`:** The base default returns `false`, rejecting all webhooks with `401`/`400`.
- **Not resetting `request.Body.Position = 0` (or omitting `leaveOpen: true`)** in `ValidateWebhookAsync()`: leaves an empty stream for `ProcessWebhookAsync()`.
- **Throwing from `SubmitOrderAsync()`:** Catch errors and return a result that says what is known (next point). When a provider throws after it connected, Merchello cannot know whether the order arrived and does not send it again by itself.
- **Using `Failed` for everything:** Return `FulfilmentOrderResult.Refused(msg)` when the 3PL certainly does not have the order (wrong credentials, invalid request). Use `Unclear(msg)` when the order may have arrived and you cannot find out, for example after a timeout or a lost connection: Merchello stops and asks staff to confirm that the 3PL does not have it. `Failed(msg)` is retried by `FulfilmentRetryJob`, so use it only when sending the order again does no harm. Merchello does not read the error text. A store cannot change its 3PL account while an order may still be at the old one.
- **Sending an order twice:** Set `RecognisesRepeatedOrders = true` in the metadata only when the 3PL itself refuses or recognises a second order with the same `OrderId` or `OrderNumber`, or when you look for the first one yourself. Merchello then sends an order again after an interrupted attempt. `request.MayHaveArrivedBefore` tells you that an earlier attempt may have arrived. Without this setting the order waits as `FulfilmentFailed` until staff confirm in the backoffice, or with `?isConfirmedNotReceived=true` on `fulfillment/release` or `fulfillment/retry`.
- **Caching `HttpClient` in a field:** Call `httpClientFactory.CreateClient(...)` per request.
- **Forgetting Advanced Mode or Warehouse assignment:** Provider won't receive orders until both are configured.

## Reference & Related Guides

- **Built-in providers:** [ShipBob](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobFulfilmentProvider.cs) (REST, webhooks, polling, product/inventory sync) · [Supplier Direct](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/SupplierDirect/SupplierDirectFulfilmentProvider.cs) (Email/FTP/SFTP CSV, `OnPaid`/`ExplicitRelease`)
- **Contracts:** [IFulfilmentProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) · [FulfilmentProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs) · [FulfilmentProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderMetadata.cs)
- **Related:** [Extension Manager](extension-manager.md) · [Fulfilment Overview](../fulfilment/fulfilment-overview.md) · [Store Settings](../store-configuration/store-settings.md) · [Background Jobs](../background-jobs/background-jobs.md)
