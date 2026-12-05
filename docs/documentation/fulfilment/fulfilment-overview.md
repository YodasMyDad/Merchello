# Fulfilment System Overview

Merchello keeps **shipping** (customer-facing checkout rates) strictly separate from **fulfilment** (post-payment 3PL order submission, tracking, and inventory sync). This lets you quote rates from one carrier while fulfilling through any 3PL, mix self-fulfilment with 3PLs, or assign different providers per supplier/warehouse.

## Built-in Providers

| Provider | Key | API Style | Shipments Created | Capabilities |
| -------- | --- | --------- | ----------------- | ------------ |
| [ShipBob](shipbob.md) | `shipbob` | `Rest` | Via webhook | Submission, cancellation, webhooks, polling, product & inventory sync |
| [Supplier Direct](supplier-direct.md) | `supplier-direct` | `Sftp` | On submission | Email/FTP/SFTP order transmission (CSV for FTP/SFTP) |

## Provider Architecture

Fulfilment providers implement [`IFulfilmentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) (or extend [`FulfilmentProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs)) and are discovered automatically by `ExtensionManager`.

### Capabilities (`FulfilmentProviderMetadata`)

| Property | Purpose |
| -------- | ------- |
| `SupportsOrderSubmission` / `SupportsOrderCancellation` | Submit or cancel orders at the 3PL |
| `SupportsWebhooks` / `SupportsPolling` | Real-time inbound webhooks / background status polling |
| `SupportsProductSync` / `SupportsInventorySync` | Push catalog to 3PL / pull stock levels from 3PL |
| `CreatesShipmentOnSubmission` | Auto-creates a `Preparing` shipment via `FulfilmentAutoShipmentHandler` on submission (`true` for Supplier Direct, `false` for webhook-driven 3PLs like ShipBob) |
| `ApiStyle` | `FulfilmentApiStyle`: `Rest` (`0`), `GraphQL` (`1`), or `Sftp` (`2`) |

### `IFulfilmentProvider` Contract

| Group | Methods |
| ----- | ------- |
| Configuration & health | `Metadata`, `GetConfigurationFieldsAsync(ct)`, `ConfigureAsync(config, ct)`, `TestConnectionAsync(ct)` |
| Orders | `SubmitOrderAsync(request, ct)`, `CancelOrderAsync(providerReference, ct)` |
| Webhooks & testing | `ValidateWebhookAsync(httpRequest, ct)`, `ProcessWebhookAsync(httpRequest, ct)`, `GetWebhookEventTemplatesAsync(ct)`, `GenerateTestWebhookPayloadAsync(request, ct)` |
| Polling & sync | `PollOrderStatusAsync(providerReferences, ct)`, `SyncProductsAsync(products, ct)`, `GetInventoryLevelsAsync(ct)` |

## Order Submission & Trigger Policies

Provider resolution is hierarchical: **warehouse override > supplier default** (`IFulfilmentService.ResolveProviderForWarehouseAsync()`). Shipping methods map to 3PL method names in priority order: **category mapping (`ServiceCategoryMapping_{Category}`) → `DefaultShippingMethod` → raw `Order.ShippingServiceCode`**.

Submission flow:

1. `IFulfilmentSubmissionService` checks idempotency (`Order.FulfilmentProviderReference`), trigger policy, and paid-invoice rules, then publishes cancelable `FulfilmentSubmittingNotification`.
2. `IFulfilmentService` builds a `FulfilmentOrderRequest` (`OrderId`, `OrderNumber`, `LineItems`, `ShippingAddress`, `BillingAddress`, `CustomerEmail`, `CustomerPhone`, `ShippingServiceCode`, `RequestedDeliveryDate`, `InternalNotes`, `ExtendedData`) and calls `SubmitOrderAsync()`.
3. On success, `ProviderReference` is saved and `FulfilmentSubmittedNotification` fires (triggering `FulfilmentAutoShipmentHandler` at priority `1900`, timeline logging, emails, and webhooks).

### Trigger Policies

- **`OnPaid`** (default) — `FulfilmentOrderSubmissionHandler` (priority `1800`) submits automatically when `PaymentCreatedNotification` confirms full payment.
- **`ExplicitRelease`** (Supplier Direct only) — Staff release paid orders manually via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release`.

## Status Updates: Webhooks & Polling

### Inbound Webhooks

3PLs post real-time updates to:

```text
POST /umbraco/merchello/webhooks/fulfilment/{providerKey}
```

[`FulfilmentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/FulfilmentWebhookController.cs) validates signatures with `ValidateWebhookAsync()`, enforces atomic idempotency via `IFulfilmentService.TryLogWebhookAsync()` (using `webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or a SHA-256 payload hash fallback), and applies returned status and shipment updates via `ProcessWebhookAsync()`. (Webhook inventory updates are logged; inventory synchronization runs through `IFulfilmentSyncService`.)

### Background Jobs & Retry Configuration

Three hosted jobs run automatically:

- **`FulfilmentPollingJob`** — Polls providers with `SupportsPolling = true` for `Processing`, `PartiallyShipped`, and `Shipped` orders (fallback when webhooks fail).
- **`FulfilmentRetryJob`** — Checks every minute and retries failed submissions using exponential backoff; non-retryable errors fail fast to `OrderStatus.FulfilmentFailed`. Publishes `FulfilmentSubmissionAttemptFailedNotification` per retryable failure and `FulfilmentSubmissionFailedNotification` on terminal failure.
- **`FulfilmentCleanupJob`** — Purges expired `FulfilmentSyncLog` and `FulfilmentWebhookLog` records daily.

Configuration in `appsettings.json` (`FulfilmentSettings`):

```json
{
  "Merchello": {
    "Fulfilment": {
      "PollingIntervalMinutes": 15,
      "MaxRetryAttempts": 5,
      "RetryDelaysMinutes": [5, 15, 30, 60, 120],
      "SyncLogRetentionDays": 30,
      "WebhookLogRetentionDays": 7,
      "SupplierDirect": {
        "Enabled": true
      }
    }
  }
}
```

## Product & Inventory Sync

- **Product sync (`SyncProductsAsync`):** Sends `FulfilmentProduct` records (`ProductId`, `Sku`, `Name`, `Barcode`, `Weight`, `Length`, `Width`, `Height`, `Cost`, `CountryOfOrigin`, `HsCode`, `ExtendedData`).
- **Inventory sync (`GetInventoryLevelsAsync`):** Returns `FulfilmentInventoryLevel` entries (`Sku`, `WarehouseCode`, `AvailableQuantity`, `ReservedQuantity`, `IncomingQuantity`, `LastUpdated`).

## Building a Custom Provider

Extend `FulfilmentProviderBase`, declare `Metadata`, and override only the operations you support. `ExtensionManager` discovers the class automatically (pass external assemblies to `AddMerchello(pluginAssemblies)` if not loaded at startup):

```csharp
public class MyWarehouseProvider(IMyWarehouseClient client) : FulfilmentProviderBase
{
    public override FulfilmentProviderMetadata Metadata => new()
    {
        Key = "my-warehouse",
        DisplayName = "My Warehouse",
        SupportsOrderSubmission = true,
        SupportsWebhooks = true,
        CreatesShipmentOnSubmission = false,
        ApiStyle = FulfilmentApiStyle.Rest
    };

    public override async Task<FulfilmentOrderResult> SubmitOrderAsync(
        FulfilmentOrderRequest request,
        CancellationToken ct = default)
    {
        var response = await client.PostOrderAsync(request, ct);
        return response.Success
            ? FulfilmentOrderResult.Succeeded(response.OrderId)
            : FulfilmentOrderResult.Failed(response.Error);
    }
}
```

## Related Topics

- [ShipBob Integration](shipbob.md)
- [Supplier Direct Fulfilment](supplier-direct.md)
- [Creating Fulfilment Providers](../extending/creating-fulfilment-providers.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Notification System](../notifications/notification-system.md)
