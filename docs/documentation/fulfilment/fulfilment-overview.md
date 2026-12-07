---
description: Understand Merchello's fulfilment architecture, Advanced Mode requirement, built-in ShipBob and Supplier Direct providers, webhooks, polling, and retries.
---

# Fulfilment System Overview

Merchello keeps **shipping** (customer-facing checkout rates) strictly separate from **fulfilment** (post-payment 3PL order submission, tracking updates, and inventory sync). This lets you quote checkout rates from one carrier while fulfilling through any 3PL, mix self-fulfilment with dropship suppliers, or assign different fulfilment providers per supplier or warehouse.

!!! note "Fulfilment Providers require Advanced Mode"
    The **Fulfilment** tab under **Merchello > Providers > Fulfilment** (along with **Warehouses** and **Suppliers**) is only visible in **Advanced Mode**. It is hidden in **Simple Mode** for single-warehouse stores. To enable fulfilment providers, switch to **Advanced Mode** under **Merchello > Settings** (see [Store Settings & Modes](../store-configuration/store-settings.md)).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/providers/fulfilment</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Fulfilment Providers Workspace](../assets/screenshots/backoffice-providers-fulfilment.png){ loading=lazy }

<figcaption><strong>Fulfilment Providers &amp; Sync History:</strong> Install Supplier Direct (Email, FTP, SFTP) or ShipBob 3PL and inspect real-time sync logs.</figcaption>
</figure>

## Choosing a Fulfilment Approach

| Approach | Best For | How Orders Move |
|----------|----------|-----------------|
| **Self-Fulfilment (no provider)** | Fulfilling orders from your own stockroom | Staff pack orders and create shipments directly in **Merchello > Orders** (see [Shipments](../shipping/shipments.md)). |
| **[ShipBob](shipbob.md)** (`shipbob`) | Outsourced 3PL warehousing with live tracking & inventory sync | Submits paid orders via REST API; webhooks (plus 15-minute polling fallback) create Merchello shipments and tracking numbers automatically. |
| **[Supplier Direct](supplier-direct.md)** (`supplier-direct`) | Dropshipping or non-API suppliers | Sends paid (or explicitly released) orders via **Email**, **FTP**, or **SFTP** CSV upload and auto-creates a `Preparing` shipment. |
| **[Custom Provider](../extending/creating-fulfilment-providers.md)** | In-house WMS, ERP, or another 3PL (ShipHero, Linnworks, etc.) | Extend `FulfilmentProviderBase`; auto-discovered by `ExtensionManager`. |

## Built-in Providers

| Provider | Key | API Style | Shipments Created | Capabilities |
| -------- | --- | --------- | ----------------- | ------------ |
| [ShipBob](shipbob.md) | `shipbob` | `Rest` | Via webhook | Submission, cancellation, webhooks, polling, product & inventory sync |
| [Supplier Direct](supplier-direct.md) | `supplier-direct` | `Sftp` | On submission | Email/FTP/SFTP order transmission (CSV for FTP/SFTP) |

## Quick Setup Sequence

1. **Enable Advanced Mode** under **Merchello > Settings** so **Suppliers**, **Warehouses**, and **Merchello > Providers > Fulfilment** appear in the navigation tree.
2. **Configure your provider** under **Merchello > Providers > Fulfilment** (enter API credentials, map shipping speed categories, and run **Test** to verify connectivity).
3. **Assign to a Supplier or Warehouse:** Set the provider as a default on a supplier (**Merchello > Suppliers > [Supplier]**) or as a warehouse-specific override (**Merchello > Warehouses > [Warehouse]**). Resolution priority is **warehouse override > supplier default**.
4. **Verify webhooks (for 3PLs):** Register `https://your-site.com/umbraco/merchello/webhooks/fulfilment/{providerKey}` in your 3PL portal and test using the backoffice **Test** modal.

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

- **`OnPaid`** (default): `FulfilmentOrderSubmissionHandler` (priority `1800`) submits automatically when `PaymentCreatedNotification` confirms full payment.
- **`ExplicitRelease`** (Supplier Direct only): Staff release paid orders manually via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release`.

## Status Updates: Webhooks & Polling

### Inbound Webhooks

3PLs post real-time updates to:

```text
POST /umbraco/merchello/webhooks/fulfilment/{providerKey}
```

[`FulfilmentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/FulfilmentWebhookController.cs) validates signatures with `ValidateWebhookAsync()`, enforces atomic idempotency via `IFulfilmentService.TryLogWebhookAsync()` (using `webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or a SHA-256 payload hash fallback), and applies returned status and shipment updates via `ProcessWebhookAsync()`. (Webhook inventory updates are logged; inventory synchronization runs through `IFulfilmentSyncService`.)

### Background Jobs & Retry Configuration

Three hosted jobs run automatically:

- **`FulfilmentPollingJob`:** Polls providers with `SupportsPolling = true` for `Processing`, `PartiallyShipped`, and `Shipped` orders (fallback when webhooks fail).
- **`FulfilmentRetryJob`:** Checks every minute and retries failed submissions using exponential backoff; non-retryable errors fail fast to `OrderStatus.FulfilmentFailed`. Publishes `FulfilmentSubmissionAttemptFailedNotification` per retryable failure and `FulfilmentSubmissionFailedNotification` on terminal failure.
- **`FulfilmentCleanupJob`:** Purges expired `FulfilmentSyncLog` and `FulfilmentWebhookLog` records daily.

Configuration in `appsettings.json` (`FulfilmentSettings`; configuring `RetryDelaysMinutes` cleanly replaces the default array rather than appending):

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

Extend `FulfilmentProviderBase`, declare `Metadata`, and override only the operations your 3PL supports; `ExtensionManager` discovers implementations automatically and registers them under **Merchello > Providers > Fulfilment**. See [Creating Fulfilment Providers](../extending/creating-fulfilment-providers.md) for the complete guide.

## Next Steps

- [ShipBob Integration](shipbob.md): REST 3PL setup, webhooks, tags, and inventory sync
- [Supplier Direct Fulfilment](supplier-direct.md): dropship Email/FTP/SFTP profiles and security
- [Store Settings & Modes](../store-configuration/store-settings.md): switching to Advanced Mode
- [Creating Fulfilment Providers](../extending/creating-fulfilment-providers.md): building your own 3PL plugin
- [Background Jobs](../background-jobs/background-jobs.md): polling, retry, and cleanup job details
- [Notification System](../notifications/notification-system.md): `FulfilmentSubmittingNotification` and failure hooks
