# ShipBob Integration

The built-in **ShipBob** provider (`key: "shipbob"`, [`ShipBobFulfilmentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobFulfilmentProvider.cs)) connects Merchello to [ShipBob's](https://www.shipbob.com) REST API for order submission, cancellation, real-time webhook tracking, status polling, product sync, and inventory sync.

## Capabilities

Supports order submission, cancellation, webhooks, status polling, product sync, and inventory sync. `CreatesShipmentOnSubmission` is `false` — shipments and tracking details are created from incoming ShipBob webhooks.

## Configuration

Generate a Personal Access Token (PAT) in ShipBob (**Settings > Integrations > Developer API**) with scopes: `orders_read`, `orders_write`, `products_read`, `products_write`, `inventory_read`, `webhooks_read`, `webhooks_write`.

| Setting Key | Label | Required | Default / Notes |
| ----------- | ----- | -------- | --------------- |
| `PersonalAccessToken` | Personal Access Token | Yes | Stored encrypted |
| `ChannelId` | Channel ID | Yes | Numeric ShipBob channel ID |
| `WebhookSecret` | Webhook Secret | No | Strongly recommended; HMAC-SHA256 verification |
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

- **Submission:** Maps recipient, address, products, and resolved shipping method to ShipBob, attaching `internal_notes`, `requested_delivery` (`yyyy-MM-dd`), and `ExtendedData` entries as ShipBob order tags. Returns the numeric ShipBob order ID as `ProviderReference` and stores `ShipBobOrderNumber`, `ShipBobReferenceId`, `ShipBobStatus`, and `ShipBobCreatedAt` in order `ExtendedData` (prefixed `Fulfilment:`).
- **Cancellation:** Fetches the ShipBob order and cancels each shipment individually. Orders already in `fulfilled`, `completed`, or `delivered` status cannot be cancelled.

## Webhooks & Polling

Configure ShipBob webhooks to target:

```text
POST /umbraco/merchello/webhooks/fulfilment/shipbob
```

[`ShipBobStatusMapper`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobStatusMapper.cs) handles these ShipBob webhook topics (date-versioned and legacy):

| ShipBob Topic | Legacy Topic | Mapped `OrderStatus` |
| ------------- | ------------ | -------------------- |
| `order.shipped` | `order_shipped` | `Shipped` |
| `order.shipment.delivered` | `shipment_delivered` | `Completed` |
| `order.shipment.exception` | `shipment_exception` | `OnHold` |
| `order.shipment.on_hold` | `shipment_onhold` | `OnHold` |
| `order.shipment.cancelled` | `shipment_cancelled` | `Cancelled` |

*Note: The backoffice webhook simulator provides four test templates (`order.shipped`, `order.delivered`, `order.cancelled`, `shipment.created`).*

- **Signature validation:** [`ShipBobWebhookValidator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobWebhookValidator.cs) verifies `webhook-signature` (`v1,{base64}` HMAC-SHA256 over `{webhook-id}.{webhook-timestamp}.{body}`) with a 300-second replay window and constant-time comparison. Without a `WebhookSecret`, signature verification is skipped with a warning — always configure one in production.
- **Shipment extraction:** Tracking numbers, tracking URLs, carrier names, shipped dates, and shipped SKUs/quantities are extracted into Merchello `Shipment` records.
- **Polling fallback:** `FulfilmentPollingJob` (every 15 minutes by default) queries numeric references by ShipBob order ID and falls back to `reference_id` lookup for non-numeric references.

## Product & Inventory Sync

- **Product sync:** Upserts products by SKU, sending `Name`, `Sku`, `Barcode`, `ReferenceId` (`ProductId`), and `UnitPrice` (mapped from `FulfilmentProduct.Cost`).
- **Inventory sync:** Returns per-fulfillment-center `AvailableQuantity` (fulfillable), `ReservedQuantity` (committed), and `IncomingQuantity` (awaiting), or aggregate totals when no per-center breakdown is present.

## Troubleshooting

- **Connection test fails:** Confirm `ChannelId` and PAT scopes; enable `EnableDebugLogging` to inspect raw API responses.
- **Webhooks not arriving or rejected:** Verify the public URL, `WebhookSecret`, and server clock sync (300-second timestamp window), and check delivery history in ShipBob.
- **Orders stuck in `Processing`:** Verify ShipBob webhook subscriptions are active; `FulfilmentPollingJob` will pick up status updates as a fallback.

## Related Topics

- [Fulfilment System Overview](fulfilment-overview.md)
- [Supplier Direct Fulfilment](supplier-direct.md)
