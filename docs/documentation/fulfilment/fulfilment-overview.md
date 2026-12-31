---
description: Understand Merchello's fulfilment architecture, Advanced Mode requirement, built-in ShipBob and Supplier Direct providers, webhooks, polling, and retries.
---

# Fulfilment System Overview

Merchello keeps **shipping** (customer-facing checkout rates) strictly separate from **fulfilment** (post-payment 3PL submission, tracking updates, and inventory sync), letting you quote rates from any carrier while fulfilling via self-fulfilment, dropship suppliers, or 3PLs per supplier or warehouse.

!!! note "Requires Advanced Mode"
    **Merchello → Configuration → Providers → Fulfilment**, **Merchello → Logistics → Warehouses**, and **Merchello → Logistics → Suppliers** appear only in **Advanced Mode** (hidden in Simple Mode). Switch under **Merchello → Configuration → Store Settings** ([Store Settings & Modes](../store-configuration/store-settings.md)).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-fulfilment/edit/fulfilment</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Fulfilment Providers Workspace](../assets/screenshots/backoffice-providers-fulfilment.png){ loading=lazy }

<figcaption><strong>Fulfilment Providers &amp; Sync History:</strong> Install Supplier Direct (Email, FTP, SFTP) or ShipBob 3PL and inspect real-time sync logs.</figcaption>
</figure>

## Approaches & Built-in Providers

| Approach / Key | API Style | Shipments Created | Capabilities & Use Case |
| --- | --- | --- | --- |
| **Self-Fulfilment** *(none)* | — | Manual in **Merchello → Sales → Orders** | Own stockroom ([Shipments](../shipping/shipments.md)) |
| **[ShipBob](shipbob.md)** (`shipbob`) | `Rest` | Via inbound webhook (status also by 15m polling) | Outsourced 3PL: submission, cancellation, webhooks, polling, product & inventory sync |
| **[Supplier Direct](supplier-direct.md)** (`supplier-direct`) | `Sftp` | Auto on submission (`Preparing`) | Dropship / non-API suppliers via **Email**, **FTP**, or **SFTP** CSV upload |
| **[Custom Provider](../extending/creating-fulfilment-providers.md)** | `Rest` / `GraphQL` / `Sftp` | Configurable (`CreatesShipmentOnSubmission`) | In-house WMS/ERP or other 3PL; extend `FulfilmentProviderBase` (`ExtensionManager` auto-discovers) |

**Setup sequence:** 1. Enable **Advanced Mode** (**Merchello → Configuration → Store Settings**). 2. Configure & **Test** provider under **Merchello → Configuration → Providers → Fulfilment** (credentials + shipping speed mappings). 3. Assign as supplier default (**Merchello → Logistics → Suppliers → [Supplier]**) or warehouse override (**Merchello → Logistics → Warehouses → [Warehouse]**; priority: **warehouse override > supplier default**). 4. For 3PLs, register `https://your-site.com/umbraco/merchello/webhooks/fulfilment/{providerKey}` (or `/{providerKey}/{storeKey}` for store-scoped overrides).

## Provider Architecture & Contract

Providers implement [`IFulfilmentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/Interfaces/IFulfilmentProvider.cs) / [`FulfilmentProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/FulfilmentProviderBase.cs).

- **`FulfilmentProviderMetadata`:** `SupportsOrderSubmission`, `SupportsOrderCancellation`, `SupportsWebhooks`, `SupportsPolling`, `SupportsProductSync`, `SupportsInventorySync`, `CreatesShipmentOnSubmission` (triggers `FulfilmentAutoShipmentHandler` at priority `1900` to auto-create a `Preparing` shipment — `true` for Supplier Direct, `false` for webhook 3PLs), and `ApiStyle` (`FulfilmentApiStyle`: `Rest = 0`, `GraphQL = 1`, `Sftp = 2`).
- **`IFulfilmentProvider` methods:**
  - *Configuration & health:* `Metadata`, `GetConfigurationFieldsAsync(ct)`, `ConfigureAsync(config, ct)`, `TestConnectionAsync(ct)`
  - *Orders:* `SubmitOrderAsync(request, ct)`, `CancelOrderAsync(providerReference, ct)`
  - *Webhooks & testing:* `ValidateWebhookAsync(httpRequest, ct)`, `ProcessWebhookAsync(httpRequest, ct)`, `GetWebhookEventTemplatesAsync(ct)`, `GenerateTestWebhookPayloadAsync(request, ct)`
  - *Polling & sync:* `PollOrderStatusAsync(providerReferences, ct)`, `SyncProductsAsync(products, ct)`, `GetInventoryLevelsAsync(ct)`

## Order Submission & Trigger Policies

`IFulfilmentService.ResolveProviderForWarehouseAsync()` resolves **warehouse override > supplier default**. Shipping methods map to 3PL names via **`ServiceCategoryMapping_{Category}` → `DefaultShippingMethod` → raw `Order.ShippingServiceCode`**.

1. `IFulfilmentSubmissionService` checks idempotency (`Order.FulfilmentProviderReference`), trigger policy, and paid-invoice rules, then publishes cancelable `FulfilmentSubmittingNotification`.
2. `IFulfilmentService` builds `FulfilmentOrderRequest` (`OrderId`, `OrderNumber`, `LineItems`, `ShippingAddress`, `BillingAddress`, `CustomerEmail`, `CustomerPhone`, `ShippingServiceCode`, `RequestedDeliveryDate`, `InternalNotes`, `ExtendedData`) and calls `SubmitOrderAsync()`.
3. On success, persists `ProviderReference` and publishes `FulfilmentSubmittedNotification` (triggering `FulfilmentAutoShipmentHandler` at `1900`, timeline, emails, and webhooks).

**Trigger policies:** **`OnPaid`** (default — `FulfilmentOrderSubmissionHandler` at priority `1800` submits on `PaymentCreatedNotification` once fully paid) or **`ExplicitRelease`** (Supplier Direct only — staff release paid orders via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release`).

**Click & Collect 3PL exclusion guard:** Orders with `Order.FulfillmentType == ShipmentType.LocalPickup` are fulfilled in-store and are automatically skipped by `FulfilmentOrderSubmissionHandler` and rejected by `IFulfilmentService` submission guards—ensuring Click & Collect orders are never dispatched to an external 3PL even if the warehouse has a 3PL configured.

## Inbound Webhooks, Background Jobs & Sync

- **Inbound webhooks (`POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` or store-scoped `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}/{storeKey}`):** [`FulfilmentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/FulfilmentWebhookController.cs) enforces a **120 req/min per provider+IP** rate limit (`429`) and a **2 MB payload size cap**, requires an enabled provider (returning `404` for unknown/disabled providers or unknown/inactive `storeKey`), validates signatures (`ValidateWebhookAsync()`, which fails closed by default on `FulfilmentProviderBase` and returns `400` on invalid/missing signatures — providers with `SupportsWebhooks = true` must override it), enforces atomic idempotency via `IFulfilmentService.TryLogWebhookAsync()` (`webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or SHA-256 payload fallback; a repeat during processing gets `503` so that the 3PL tries again), and applies status/shipment updates via `ProcessWebhookAsync()`. (Webhook inventory events are logged; inventory sync runs via `IFulfilmentSyncService`.)
- **Hosted jobs:**
  - `FulfilmentPollingJob`: polls `SupportsPolling = true` providers for `Processing`, `PartiallyShipped`, `Shipped`, and `OnHold` orders. A hold that the provider placed ends when it reports a new status; a hold placed by staff stays. A reported status never takes back `Shipped` or `Completed`, except `Cancelled` where the order allows it.
  - A provider can report the same departure as a status and as a shipment. Stock leaves once, for bundles per component, whichever arrives first and however often it is repeated. That also holds when staff make, cancel or delete a shipment of such an order by hand.
  - Goods that were never reserved for the order only use stock that no other order has reserved. If there is not enough, the shipment is recorded and a warning says that its stock was not taken.
  - `FulfilmentShipmentUpdate.IsCancelled` cancels one shipment and leaves the order open; report `OrderStatus.Cancelled` only when nothing will be sent.
  - A shipment reported for a cancelled order is recorded. The order stays `Cancelled`, stock is not changed, and staff see an error on the order and a note on the invoice.
  - `FulfilmentRetryJob`: checks every minute and retries retryable submission failures with backoff. A submission that was interrupted (no answer after 15 minutes) is sent again only to a provider that recognises repeated orders (ShipBob and Supplier Direct do). Otherwise the order becomes `FulfilmentFailed` and waits until staff confirm that the provider does not have it. When an automatic submission fails before the provider is asked (for example because the database is not available, or the provider is not set up for the store of the order), the order keeps its status and shows staff that it was not sent, with **Retry Fulfilment**. The job sends it too, unless it is on hold, cancelled, no longer paid, or staff started to process it themselves. An order that was refunded in full is never sent or retried automatically: staff see why, and can still send it with **Retry Fulfilment**. When that refund fails later, the job continues. A partial refund stops nothing: such an order is also sent when its hold ends, as long as nothing more has to be paid and there is no open dispute. An order that already has a shipment is not sent by the job, an automation, a payment, the end of a hold or **Retry Fulfilment**: the provider gets the whole order and could send the same goods again. Cancel the shipment first if nothing has left yet. Staff can still release a Supplier Direct order themselves; the existing shipment is kept and no second one is made. Other non-retryable errors fail fast to `OrderStatus.FulfilmentFailed`. Publishes `FulfilmentSubmissionAttemptFailedNotification` per retryable failure and `FulfilmentSubmissionFailedNotification` on terminal failure.
  - `FulfilmentCleanupJob`: purges expired `FulfilmentSyncLog` and `FulfilmentWebhookLog` rows daily.
- **Configuration (`Merchello:Fulfilment` → `FulfilmentSettings`):** `PollingIntervalMinutes` (`15`), `MaxRetryAttempts` (`5`), `RetryDelaysMinutes` (`[5, 15, 30, 60, 120]`; configuring replaces defaults), `SyncLogRetentionDays` (`30`), `WebhookLogRetentionDays` (`7`), `SupplierDirect:Enabled` (`true`). See [Configuration Reference](../getting-started/configuration-reference.md).
- **Product & inventory sync:** `SyncProductsAsync` pushes `FulfilmentProduct` (`ProductId`, `Sku`, `Name`, `Barcode`, `Weight`, `Length`, `Width`, `Height`, `Cost`, `CountryOfOrigin`, `HsCode`, `ExtendedData`); `GetInventoryLevelsAsync` returns `FulfilmentInventoryLevel` (`Sku`, `WarehouseCode`, `AvailableQuantity`, `ReservedQuantity`, `IncomingQuantity`, `LastUpdated`). When the inventory cannot be read, the sync log shows the failure.
- **Changing the 3PL account:** While open orders are at an account, Merchello refuses to delete the provider or to change the setting that names the account (for ShipBob the Channel ID). This holds for the global settings and for a store's own. Ship, complete or cancel the orders first. A new token for the same account can be saved at any time.

## Next Steps

- [ShipBob Integration](shipbob.md) · [Supplier Direct Fulfilment](supplier-direct.md)
- [Store Settings & Modes](../store-configuration/store-settings.md) · [Creating Fulfilment Providers](../extending/creating-fulfilment-providers.md)
- [Background Jobs](../background-jobs/background-jobs.md) · [Notification System](../notifications/notification-system.md)
