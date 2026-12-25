---
description: Connect Merchello to ShipBob for automated 3PL order submission, webhook shipment tracking, polling fallback, and product/inventory sync.
---

# ShipBob Integration

The built-in **ShipBob** provider (`key: "shipbob"`, [`ShipBobFulfilmentProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobFulfilmentProvider.cs)) connects Merchello to [ShipBob's](https://www.shipbob.com) REST API for order submission, cancellation, real-time webhook tracking, status polling, product sync, and inventory sync.

!!! note "Requires Advanced Mode"
    Fulfilment providers are configured under **Merchello → Configuration → Providers → Fulfilment**, which is only visible in **Advanced Mode**. Switch modes in **Merchello → Configuration → Store Settings** if you do not see the **Fulfilment** tab (see [Store Settings & Modes](../store-configuration/store-settings.md)).

## Capabilities

Supports order submission, cancellation, webhooks, status polling, product sync, and inventory sync. `CreatesShipmentOnSubmission` is `false`. Shipments and tracking details come from ShipBob webhooks. Polling is the fallback for the order status; it does not create shipments. **Without webhooks, orders get no shipments, no tracking, and no shipment emails.**

## Step-by-Step Setup & Testing

1. **Generate a ShipBob PAT:** In your ShipBob Dashboard (**Settings → Integrations → Developer API**), create a Personal Access Token with scopes: `orders_read`, `orders_write`, `products_read`, `products_write`, `inventory_read`, `webhooks_read`, `webhooks_write`. Also note your numeric **Channel ID** (**Settings → Channels**).
2. **Configure in Merchello:** Open **Merchello → Configuration → Providers → Fulfilment**, click **Configure** on **ShipBob**, enter your credentials and shipping-speed category mappings, and save.
3. **Register webhooks & copy `WebhookSecret`:** Configure ShipBob webhooks to POST to `https://your-site.com/umbraco/merchello/webhooks/fulfilment/shipbob` (or `.../fulfilment/shipbob/{storeKey}` for multi-store overrides) and paste the **Webhook Secret** back into Merchello exactly as ShipBob shows it, including `whsec_`.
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

Shipping method resolution follows priority: **category mapping → `DefaultShippingMethod` → raw `Order.ShippingServiceCode` → `Standard`**. ShipBob requires a value, and creates a new shipping method when it does not know the name.

## Order Submission & Cancellation

- **Submission & unit pricing:** Maps recipient, shipping address, line items, and resolved shipping method to ShipBob. Line-item `UnitPrice` is sent in **store currency** (`UnitPriceInStoreCurrency ?? UnitPrice`). Orders are sent with type `DTC`, the order ID as `reference_id`, and each product's **SKU** as its product reference, so ShipBob finds the product you already have there. A product whose SKU ShipBob does not know is created. If ShipBob already received the order (for example, its answer to the first attempt was lost), Merchello uses that order instead of failing. Returns the numeric ShipBob order ID as `ProviderReference` and stores `ShipBobOrderNumber`, `ShipBobReferenceId`, `ShipBobStatus`, and `ShipBobCreatedAt` in order `ExtendedData` (prefixed `Fulfilment:`).
- **Order tags (`ExtendedData` allowlist):** Merchello attaches `internal_notes`, `requested_delivery` (`yyyy-MM-dd`), and **only explicitly allowlisted `ExtendedData` keys** as ShipBob order tags:
  - Allowed keys: `WarehouseId`, `WarehouseName`, `GiftMessage`, `CustomerNotes`, `PurchaseOrderNumber`, `Priority`, and any custom key prefixed with **`ShipBob:`**.
  - Keys prefixed with `SupplierDirect:` or `Fulfilment:`, as well as any key containing secret-like substrings (`password`, `secret`, `token`, `apikey`, `credential`, `auth`, `fingerprint`, `privatekey`, `connectionstring`), are always blocked so sensitive metadata is never leaked to ShipBob.
- **Cancellation:** Fetches the ShipBob order and cancels each shipment that is not cancelled yet. Orders already in `fulfilled`, `completed`, or `delivered` status cannot be cancelled.

## Webhooks & Polling

Configure ShipBob webhooks to target (rate-limited to **120 req/min per provider+IP** with a **2 MB** payload cap):

```text
POST /umbraco/merchello/webhooks/fulfilment/shipbob
POST /umbraco/merchello/webhooks/fulfilment/shipbob/{storeKey}  # multi-store override
```

A webhook is only a signal. After checking the signature, Merchello reads the order from ShipBob and works from the current state of all its parcels, so late, repeated, and out-of-order events do no harm. If ShipBob cannot be reached, the webhook is refused and ShipBob sends it again. Any topic can be subscribed to; these are the useful ones (date-versioned and legacy names):

| ShipBob Topic | Legacy Topic | What it tells |
| ------------- | ------------ | ------------- |
| `order.shipped` | `order_shipped` | A parcel left ShipBob |
| `order.delivered` | | The order was delivered |
| `order.shipment.delivered` | `shipment_delivered` | A parcel was delivered |
| `order.shipment.exception` | `shipment_exception` | A parcel cannot be fulfilled |
| `order.shipment.on_hold` | `shipment_onhold` | A parcel is on hold |
| `order.shipment.cancelled` | `shipment_cancelled` | A parcel was cancelled |

`return.*`, `wro.*`, and `billing.*` events, and orders that did not come from this Merchello site, are accepted and ignored. This lets several sites share one ShipBob account. An event for an order that is still being submitted is refused, so ShipBob sends it again. With [several stores](../global-commerce/multi-store.md) on one account, give each store its own webhook URL: an event sent to the wrong store is ignored, and polling updates the order's status but adds no shipment.

### Order status

A ShipBob order has one or more parcels. The order status follows from all of them ([ShipBob status reference](https://developer.shipbob.com/2026-01/status-reference)):

| Parcels at ShipBob | Merchello `OrderStatus` |
| ------------------ | ----------------------- |
| All delivered | `Completed` |
| All left ShipBob | `Shipped` |
| Some left, others are still there, on hold, or cancelled and not replaced | `PartiallyShipped` |
| None left, at least one on hold or with an exception | `OnHold` |
| None left, no problems | `Processing` |
| All cancelled | `Cancelled` |

- **One cancelled parcel cancels only that parcel.** Its shipment is cancelled and the goods that left stock with it are reserved for the order again. If the order was `Shipped`, it goes back to `PartiallyShipped`, or to `Processing` when nothing else has left, and staff get a note on the invoice. This happens once per cancelled parcel, and only for a parcel that Merchello had recorded. A status you set afterwards is kept.
- **A parcel cancelled on a `Completed` order** puts its goods back in free stock. The order stays `Completed` and staff get a note.
- **A parcel that replaces a cancelled one** takes over its goods, whichever ShipBob reports first.
- **Polling never moves an order back.** It sees the whole order, not its parcels. If the event for a cancelled parcel is lost, the order stays `Shipped` and its page shows which parcel was cancelled.
- **A delivery problem** (`DeliveryException`) is shown on the order. The order stays `Shipped`, because the parcel has left ShipBob.
- **A parcel sent after you cancelled the order** is recorded with its tracking. The order stays `Cancelled`, stock is not changed, and staff see an error on the order and a note on the invoice.

### Shipment emails

A parcel sends the `shipment.created` and `shipment.shipped` emails once, when a webhook first tells Merchello about it. That is also so when polling marked the order `Shipped` earlier, and for a replacement parcel, whether ShipBob reports it before or after the cancellation. No shipment email is sent when:

- the parcel is already delivered when Merchello first hears about it, whatever the order's status is.
- the order was already `Shipped` or `Completed` when you upgraded to the first version with this rule, and its parcels are recorded only now. A later parcel that replaces a recorded one does send the emails, because it has new tracking. If ShipBob names no items for a second parcel, Merchello cannot tell whether it is new and sends nothing.
- ShipBob cancels a parcel.

The shipment, its tracking, and the `shipment.*` webhooks are the same with or without the email. The `order.status_changed` email is separate: it is still sent when ShipBob reports a new status for the whole order, such as `Completed` on delivery.

### Holds

ShipBob can end a hold it placed itself. If you put the order on hold, or a payment on it is disputed, the order stays `OnHold` until you use [**Release hold**](../orders/order-holds.md) on the order. ShipBob's status, shipments, and tracking are still recorded. A ShipBob cancellation still cancels the order.

*The backoffice webhook simulator provides test templates for all six topics. Simulated webhooks are handled from their own payload; ShipBob is not contacted.*

!!! warning "Webhook signature validation fails closed"
    [`ShipBobWebhookValidator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Providers/ShipBob/ShipBobWebhookValidator.cs) verifies `webhook-signature` (`v1,{base64}` HMAC-SHA256 over `{webhook-id}.{webhook-timestamp}.{body}`, keyed with the base64-decoded part of the secret after `whsec_`) with a 300-second replay window and constant-time comparison. A secret saved in another form for an earlier version keeps working. If `WebhookSecret` is not configured, Merchello **rejects all incoming ShipBob webhooks**. Always configure `WebhookSecret` before enabling webhooks.

!!! warning "ShipBob switches off a webhook that keeps failing"
    ShipBob retries a failed event for about a day and disables the webhook after 5 days of failures. Check the webhook in ShipBob after fixing a problem, enable it again, and use ShipBob's option to recover failed messages.

- **Shipment extraction:** Tracking numbers, tracking URLs, carrier names, shipped dates, and shipped SKUs/quantities are read from the ShipBob order into Merchello `Shipment` records, one per parcel.
- **Polling fallback:** `FulfilmentPollingJob` (every 15 minutes by default) asks for up to 100 orders per call, by ShipBob order ID or by `reference_id` for non-numeric references. Orders that ShipBob put on hold are polled too, so their status recovers without webhooks.

## Product & Inventory Sync

- **Product sync:** Looks each product up by its exact SKU and creates or updates it, sending `Name`, `Sku`, and `Barcode`. Barcodes added in ShipBob are kept. If the lookup fails, nothing is created and the error is in the sync log.
- **Inventory sync:** Returns per-fulfillment-center `AvailableQuantity` (fulfillable), `ReservedQuantity` (committed), and `IncomingQuantity` (awaiting), or aggregate totals when no per-center breakdown is present.

## Troubleshooting

- **Connection test fails:** Confirm `ChannelId` and PAT scopes; enable `EnableDebugLogging` to inspect raw API responses.
- **Webhooks rejected (`400` / `404`) or not arriving:** `400 Bad Request` indicates that ShipBob could not be reached to read the order (check the access token and its `orders_read` scope), or an invalid or missing signature (confirm `WebhookSecret` is configured—empty secrets fail closed—and check server clock sync against the 300-second replay window); `404 Not Found` indicates the ShipBob provider is disabled/unknown or the `{storeKey}` is unknown/inactive. Also verify your public HTTPS URL and inspect delivery logs in ShipBob.
- **Orders stuck in `Processing`:** Verify ShipBob webhook subscriptions are active; `FulfilmentPollingJob` will pick up status updates every 15 minutes as a fallback.

## Next Steps

- [Fulfilment System Overview](fulfilment-overview.md): trigger policies, retry backoff, and background jobs
- [Supplier Direct Fulfilment](supplier-direct.md): sending orders directly to non-API suppliers
- [Shipments](../shipping/shipments.md): viewing shipments and tracking details in Merchello
