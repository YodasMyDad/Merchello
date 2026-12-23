---
description: Connect Merchello to ShipBob for automated 3PL order submission, webhook shipment tracking, polling fallback, and product/inventory sync.
---

# ShipBob Integration

The built-in **ShipBob** provider (`key: "shipbob"`, [`ShipBobFulfilmentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobFulfilmentProvider.cs)) connects Merchello to [ShipBob's](https://www.shipbob.com) REST API for order submission, cancellation, real-time webhook tracking, status polling, product sync, and inventory sync.

!!! note "Requires Advanced Mode"
    Fulfilment providers are configured under **Merchello → Configuration → Providers → Fulfilment**, which is only visible in **Advanced Mode**. Switch modes in **Merchello → Configuration → Store Settings** if you do not see the **Fulfilment** tab (see [Store Settings & Modes](../store-configuration/store-settings.md)).

## Capabilities

Supports order submission, cancellation, webhooks, status polling, product sync, and inventory sync. `CreatesShipmentOnSubmission` is `false`. Shipments and tracking details are created from incoming ShipBob webhooks (with `FulfilmentPollingJob` as a fallback).

## Step-by-Step Setup & Testing

1. **Generate a ShipBob PAT:** In your ShipBob Dashboard (**Settings → Integrations → Developer API**), create a Personal Access Token with scopes: `orders_read`, `orders_write`, `products_read`, `products_write`, `inventory_read`, `webhooks_read`, `webhooks_write`. Also note your numeric **Channel ID** (**Settings → Channels**).
2. **Configure in Merchello:** Open **Merchello → Configuration → Providers → Fulfilment**, click **Configure** on **ShipBob**, enter your credentials and shipping-speed category mappings, and save.
3. **Register webhooks & copy `WebhookSecret`:** Configure ShipBob webhooks to POST to `https://your-site.com/umbraco/merchello/webhooks/fulfilment/shipbob` (or `.../fulfilment/shipbob/{storeKey}` for multi-store overrides) and paste the **Webhook Secret** back into Merchello.
4. **Verify connection & webhooks:** Click **Test** on the ShipBob card to verify API connectivity (`TestConnectionAsync` returns your active fulfillment center count) and run simulated webhook deliveries before assigning ShipBob to a supplier or warehouse.
5. **Link to a Supplier or Warehouse:** Assign ShipBob under **Merchello → Logistics → Suppliers → [Supplier]** (default) or **Merchello → Logistics → Warehouses → [Warehouse]** (override).

## Configuration Fields

| Setting Key | Label | Required | Default / Notes |
| ----------- | ----- | -------- | --------------- |
| `PersonalAccessToken` | Personal Access Token | Yes | Stored encrypted |
| `ChannelId` | Channel ID | Yes | Numeric ShipBob channel ID |
| `WebhookSecret` | Webhook Secret | Yes (for webhooks) | HMAC-SHA256 verification; **webhooks fail closed if omitted** |
| `ApiVersion` | API Version | No | `2026-01` |
| `DefaultFulfillmentCenterId` | Default Fulfillment Center | No | Optional numeric ID to route all orders to one center |
| `EnableDebugLogging` | Debug Logging | No | `false` |
| `DefaultShippingMethod` | Default Shipping Method | No | `Standard` (fallback when no category mapping matches) |
| `ServiceCategoryMapping_Standard` | Standard (4–7 days) | No | `Ground` |
| `ServiceCategoryMapping_Express` | Express (2–3 days) | No | `2-Day` |
| `ServiceCategoryMapping_Overnight` | Overnight (next day) | No | `Overnight` |
| `ServiceCategoryMapping_Economy` | Economy (8+ days) | No | `Standard` |

Shipping method resolution follows priority: **category mapping → `DefaultShippingMethod` → raw `Order.ShippingServiceCode`**.

## Order Submission & Cancellation

- **Submission & unit pricing:** Maps recipient, shipping address, line items, and resolved shipping method to ShipBob. Line-item `UnitPrice` is sent in **store currency** (`UnitPriceInStoreCurrency ?? UnitPrice`). Returns the numeric ShipBob order ID as `ProviderReference` and stores `ShipBobOrderNumber`, `ShipBobReferenceId`, `ShipBobStatus`, and `ShipBobCreatedAt` in order `ExtendedData` (prefixed `Fulfilment:`).
- **Order tags (`ExtendedData` allowlist):** Merchello attaches `internal_notes`, `requested_delivery` (`yyyy-MM-dd`), and **only explicitly allowlisted `ExtendedData` keys** as ShipBob order tags:
  - Allowed keys: `WarehouseId`, `WarehouseName`, `GiftMessage`, `CustomerNotes`, `PurchaseOrderNumber`, `Priority`, and any custom key prefixed with **`ShipBob:`**.
  - Keys prefixed with `SupplierDirect:` or `Fulfilment:`, as well as any key containing secret-like substrings (`password`, `secret`, `token`, `apikey`, `credential`, `auth`, `fingerprint`, `privatekey`, `connectionstring`), are always blocked so sensitive metadata is never leaked to ShipBob.
- **Cancellation:** Fetches the ShipBob order and cancels each shipment individually. Orders already in `fulfilled`, `completed`, or `delivered` status cannot be cancelled.

## Webhooks & Polling

Configure ShipBob webhooks to target (rate-limited to **120 req/min per provider+IP** with a **2 MB** payload cap):

```text
POST /umbraco/merchello/webhooks/fulfilment/shipbob
POST /umbraco/merchello/webhooks/fulfilment/shipbob/{storeKey}  # multi-store override
```

[`ShipBobStatusMapper`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobStatusMapper.cs) handles these ShipBob webhook topics (date-versioned and legacy):

| ShipBob Topic | Legacy Topic | Mapped `OrderStatus` |
| ------------- | ------------ | -------------------- |
| `order.shipped` | `order_shipped` | `Shipped` |
| `order.shipment.delivered` | `shipment_delivered` | `Completed` |
| `order.shipment.exception` | `shipment_exception` | `OnHold` |
| `order.shipment.on_hold` | `shipment_onhold` | `OnHold` |
| `order.shipment.cancelled` | `shipment_cancelled` | `Cancelled` |

ShipBob can end a hold it placed itself. If you put the order on hold, or a payment on it is disputed, the order stays `OnHold` until you use [**Release hold**](../orders/order-holds.md) on the order. ShipBob's status, shipments, and tracking are still recorded. A ShipBob cancellation still cancels the order.

*The backoffice webhook simulator provides test templates for all five topics (`order.shipped`, `order.shipment.delivered`, `order.shipment.cancelled`, `order.shipment.exception`, `order.shipment.on_hold`).*

!!! warning "Webhook signature validation fails closed"
    [`ShipBobWebhookValidator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobWebhookValidator.cs) verifies `webhook-signature` (`v1,{base64}` HMAC-SHA256 over `{webhook-id}.{webhook-timestamp}.{body}`) with a 300-second replay window and constant-time comparison. If `WebhookSecret` is not configured, Merchello **rejects all incoming ShipBob webhooks**. Always configure `WebhookSecret` before enabling webhooks.

- **Shipment extraction:** Tracking numbers, tracking URLs, carrier names, shipped dates, and shipped SKUs/quantities are extracted into Merchello `Shipment` records.
- **Polling fallback:** `FulfilmentPollingJob` (every 15 minutes by default) queries numeric references by ShipBob order ID and falls back to `reference_id` lookup for non-numeric references.

## Product & Inventory Sync

- **Product sync:** Upserts products by SKU, sending `Name`, `Sku`, `Barcode`, `ReferenceId` (`ProductId`), and `UnitPrice` (mapped from `FulfilmentProduct.Cost`).
- **Inventory sync:** Returns per-fulfillment-center `AvailableQuantity` (fulfillable), `ReservedQuantity` (committed), and `IncomingQuantity` (awaiting), or aggregate totals when no per-center breakdown is present.

## Troubleshooting

- **Connection test fails:** Confirm `ChannelId` and PAT scopes; enable `EnableDebugLogging` to inspect raw API responses.
- **Webhooks rejected (`400` / `404`) or not arriving:** `400 Bad Request` indicates an invalid or missing signature (confirm `WebhookSecret` is configured—empty secrets fail closed—and check server clock sync against the 300-second replay window); `404 Not Found` indicates the ShipBob provider is disabled/unknown or the `{storeKey}` is unknown/inactive. Also verify your public HTTPS URL and inspect delivery logs in ShipBob.
- **Orders stuck in `Processing`:** Verify ShipBob webhook subscriptions are active; `FulfilmentPollingJob` will pick up status updates every 15 minutes as a fallback.

## Next Steps

- [Fulfilment System Overview](fulfilment-overview.md): trigger policies, retry backoff, and background jobs
- [Supplier Direct Fulfilment](supplier-direct.md): sending orders directly to non-API suppliers
- [Shipments](../shipping/shipments.md): viewing shipments and tracking details in Merchello
