---
description: Expose your Merchello store via the Universal Commerce Protocol (UCP) for AI agents and external commerce platforms.
---

# Universal Commerce Protocol (UCP)

Merchello implements UCP **`v2026-08-25`** via [`UCPProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/UCPProtocolAdapter.cs) so AI agents and external platforms can discover store capabilities, search/inspect catalogs, manage carts and checkout sessions, complete payments (including AP2 cryptographic mandates), and track orders over JSON/HTTP. UCP orders are tagged `Invoice.Source.Type = "ucp"`.

!!! warning "Security"
    UCP exposes transactional endpoints (`/api/v1/checkout-sessions`, `/api/v1/orders`, `/api/v1/carts`, `/api/v1/catalog`). Enable only needed capabilities under **Merchello → Store Settings → Integrations → Universal Commerce (UCP)**, keep `RequireHttps: true` in production, and replace default `["*"]` in **Allowed Agents** with explicit agent profile URIs.

## Discovery & Capability Negotiation

[`WellKnownController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/WellKnownController.cs) serves `GET /.well-known/ucp` with `Cache-Control` (min `max-age=60`), `ETag` (`304 Not Modified`), and `Vary: UCP-Agent`. Manifests emit `v2026-08-25` map-of-arrays registries (`ucp.services`, `ucp.capabilities`, `ucp.payment_handlers`) and top-level `keys[]` (RFC 7517 ES256/P-256 public JWKs). When `UCP-Agent: profile="...", version="2026-08-25"` is sent, Merchello applies **server-selects** negotiation (exact version matching, namespace authority binding, multi-parent transitive orphan pruning) and returns only the compatible intersection.

| Type | Setting Key | UCP Namespace | Default | Implementation Notes |
| --- | --- | --- | --- | --- |
| Capability | `Checkout` | `dev.ucp.shopping.checkout` | `true` | Implemented |
| Capability | `Order` | `dev.ucp.shopping.order` | `true` | Implemented |
| Capability | `Cart` | `dev.ucp.shopping.cart` | `false` | Implemented (including idempotent `cart_id` conversion) |
| Capability | `IdentityLinking` | `dev.ucp.common.identity_linking` | `false` | Not available: Merchello has no sign-in where a shopper connects an account to an agent. The setting has no effect |
| Capability | `CatalogSearch` | `dev.ucp.shopping.catalog.search` | `false` | `POST /api/v1/catalog/search` |
| Capability | `CatalogLookup` | `dev.ucp.shopping.catalog.lookup` | `false` | `POST /api/v1/catalog/lookup`, `POST /api/v1/catalog/product` |
| Extension | `Discount` | `dev.ucp.shopping.discount` | `true` | Auto & code discounts, positional JSONPath allocations |
| Extension | `Fulfillment` | `dev.ucp.shopping.fulfillment` | `true` | Multi-group shipping, destinations, live & flat rates |
| Extension | `BuyerConsent` | `dev.ucp.shopping.buyer_consent` | `false` | Business defaults, platform overrides, SMS phone validation |
| Extension | `Ap2Mandates` | `dev.ucp.common.payment.ap2_mandate` | `false` | `merchant_authorization` JCS detached JWS + `checkout_mandate` SD-JWT verification |

## Protocol Endpoints

All discovery and transactional routes enforce the `"ucp"` rate-limit policy (**120 req/min per remote IP** `ucp-ip:{ip}`, queue `10`, never partitioned by `UCP-Agent`) and return structured `{ code, content, continue_url? }` errors.

A request body can be up to 256 KB. A checkout or cart request can have up to 50 line items, and `buyer`, `context`, `signals` and `attribution` up to 8,192 characters each. A larger request is refused with `400 request_too_large`, and nothing is changed.

| Controller | Method & Route | Description |
| --- | --- | --- |
| [`UcpCheckoutSessionsController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCheckoutSessionsController.cs) | `POST /api/v1/checkout-sessions` | Create session (optional `cart_id` for idempotent conversion) |
| `UcpCheckoutSessionsController.cs` | `GET /api/v1/checkout-sessions/{sessionId}` | Retrieve state (including terminal `completed`/`canceled` snapshots) |
| `UcpCheckoutSessionsController.cs` | `PUT /api/v1/checkout-sessions/{sessionId}` | Full replacement of line items, buyer/consent, fulfillment, discounts |
| `UcpCheckoutSessionsController.cs` | `POST /api/v1/checkout-sessions/{sessionId}/complete` | Process one `payment.instruments[]` entry of an offered [payment handler](#payment-handlers), verify AP2 mandates if negotiated, return Checkout + `order` |
| `UcpCheckoutSessionsController.cs` | `POST /api/v1/checkout-sessions/{sessionId}/cancel` | Cancel session (`status: "canceled"`) |
| [`UcpCartController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCartController.cs) | `POST /api/v1/carts`, `GET`/`PUT /api/v1/carts/{cartId}`, `POST .../cancel` | Pre-checkout cart lifecycle (cancel returns final pre-deletion state) |
| [`UcpOrdersController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpOrdersController.cs) | `GET /api/v1/orders/{orderId}` | UCP order (`line_items`, `fulfillment.expectations`, `fulfillment.events`, `adjustments`, `totals`). When an order holds prices with and without tax, each line also has `item.display_price` and `display_subtotal`: the price as the shopper saw it, in minor units. `item.price` and the line `totals` keep the entered price |
| [`UcpCatalogController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCatalogController.cs) | `POST /api/v1/catalog/search`, `/lookup`, `/product` | Filtered/cursor-paginated search (`filters.categories` takes a Google category, product type or collection; several mean any of them, and `total_count` counts every match); batch lookup by ID/SKU/handle (max 50) with `inputs` correlation; interactive `selected`/`preferences` variant narrowing. `availability.status` is `in_stock`, `backorder`, `out_of_stock` or `discontinued`, from the same stock rule as the product page |

Session `status` values ([`ProtocolSessionStatuses.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Constants/ProtocolSessionStatuses.cs)): `incomplete`, `requires_escalation`, `ready_for_complete`, `complete_in_progress`, `completed`, `canceled`.

## Payment Handlers

`ucp.payment_handlers` lists only the payment methods with which an agent can finish the payment by itself. A method that first needs a payment session, a redirect or a check in the buyer's browser is not offered. This applies to Stripe, PayPal, Braintree, WorldPay and the other card gateways: there the buyer pays on the shop's checkout page.

- **Purchase Order** can be offered when it is enabled and shown in the checkout. It needs a purchase order number in the credential (`purchaseOrderNumber`). For some buyers the answer is `account_required`: the buyer must place that order on the checkout page and may have to sign in, because an agent cannot prove whose account it is.
- **Manual Payment** and **Gift Card** are never offered, and `complete` refuses them. Manual Payment records money without taking it, so only staff can use it. The buyer redeems a gift card on the checkout page.
- A custom provider with a plain form (`DirectForm`, no invoice needed first) is offered. Any provider can decide for itself with [`IAgentPaymentProvider`](../extending/creating-payment-providers.md#companion-capability-interfaces-non-breaking).
- When a shop has no method for agents, `payment_handlers` is empty and each session is handed to the buyer (see below).
- **Payment method fee:** an agent pays the same fee as a shopper. Send the chosen handler in `payment.instruments` when creating or updating the session, and the fee is in `totals` (`type: "fee"`). When the fee or total changes only on `complete`, nothing is charged: the answer is `200` with the checkout, its new total and the message code `total_changed`. Complete again to accept the new total.
- **An agent pays only what it was shown.** The total and currency of the last answer, and the products, address and delivery behind it, are compared with the invoice right before the charge. With AP2, the signed amount and currency are compared too. A difference gives `total_changed`, or `checkout_changed` when the total is the same, and nothing is charged. A group with only one delivery option has it selected from the first answer, with its price in the total.
- **Changes after tax:** what an `IAmountAdjuster` adds to or takes off the total has its own row in `totals` (`type: "adjustment"`, below zero for a credit), in the session and in the order. The total is always what is charged.
- **Other currencies:** the total of the session is worked out in the currency of the session in the same way as the invoice, so both are equal to the smallest unit.

### After `complete`

| Answer | Meaning |
| --- | --- |
| `completed` with `order` | The order is paid, or placed on a purchase order |
| `complete_in_progress`, message `payment_processing` | The gateway has not confirmed the payment yet, or gave no clear answer. Do not pay again; `complete` and `cancel` answer `409`. `GET` shows the result, once the gateway or the shop's staff confirm it |
| `complete_in_progress`, message `payment_incomplete` | Only a part of the total was paid. The shop has a note on the order and contacts the buyer |
| `requires_escalation`, message `payment_requires_buyer` | The bank wants the buyer to confirm. The buyer pays through the `continue_url` |
| `400 payment_failed` | The payment was declined. The agent can try again |

Emails, webhooks and other events for a new order are sent once it is paid, and once only. A purchase order sends them when it is placed.

## Required Fields

An agent must give what the checkout page asks of a shopper: name, email, address, and by default a phone number (**Billing phone required** in Store Settings). Until then the session is `incomplete`, with a message for each missing field: code `missing` and the `path` of the field, such as `$.buyer.phone_number`. `complete` answers `200` with the same messages, and nothing is charged. Without a billing address in `payment.instruments`, the order gets the delivery address.

UCP has no field for a company name. When the shop requires one, the session is handed to the buyer.

## Steps for the Buyer (`requires_escalation`)

An agent buys under the rules of the checkout page. When the buyer has to do something in person, the session has the status `requires_escalation`, a message with one of these codes, and a `continue_url`:

| Message code | Reason |
| --- | --- |
| `account_required` | The shop does not allow guest checkout, the basket holds a digital product or subscription that needs an account, or the buyer must place this purchase order on the checkout page |
| `terms_required` | The buyer must agree to the order terms (**Checkbox required** in Store Settings) |
| `recurring_billing_consent_required` | The buyer must agree to recurring billing |
| `payment_method_unavailable` | The shop has no payment method that an agent can use |
| `missing` | The shop requires a company name |
| `buyer_is_paying` | The buyer opened the link and has started to pay |
| `payment_requires_buyer` | The bank wants the buyer to confirm the payment |

`complete` then answers `200` with the checkout, the same messages and the link, as UCP `2026-08-25` asks. Nothing is charged. Always read `status`: only `completed` means that there is an order. As in earlier versions, `400` remains for an unknown payment handler, a declined payment, and a checkout without an email address, a delivery destination, a delivery option or enough stock.

The `continue_url` (`/ucp/checkout/{token}`) opens the basket, addresses, delivery choice and currency of the session on the shop's checkout page. The link is valid for 6 hours and each answer has a new one. Everyone with the link sees the buyer's basket, name, address, email and phone number, so the agent must give it only to the buyer. The link cannot be guessed, stops working when the order is placed or the session ends, and is not passed on to other sites. The pages behind it are not cached or indexed. Merchello does not log it, but your web server's own access log has the path.

- **One basket:** the agent and the buyer share it. The link always opens the same basket, also when it is opened again, in another browser, or by a buyer who is signed in.
- **Looking at it changes nothing for the agent.** The session keeps its buyer, currency, fee, delivery method and total, also when the visitor is signed in, until the visitor changes something on the page.
- **A signed-in buyer** gets their own prices and tax, and the order in their account, when they press **Pay**. If that changes the total, the page shows the new total first and charges only after another press. If nothing was charged and the agent pays after all, the order has the agent's buyer and total again.
- **The visitor's own basket comes back** when the agent's order is paid. For a guest it is remembered in the cookie `MerchOwnBasketId`. Outside the checkout the visitor keeps their own currency and country the whole time.
- **No reminders from the shop.** The checkout of an agent is not tracked as an abandoned checkout, so its buyer gets no recovery emails.
- **Only one of them pays.** Once the buyer has started to pay, `complete` no longer charges and `cancel` answers `409`. When it is certain after 15 minutes that no payment was begun, for example because the server restarted, both can pay again. After an order was made for the buyer, only the buyer can finish this checkout, or the agent makes a new one. While the agent's payment is in progress or its outcome is unknown, the link shows that it is no longer active.
- **The agent can read what the buyer types there.** Until the order is placed, `GET` answers with the address and email address that are on the checkout page at that moment. What the buyer typed is not in the answer for a completed checkout.
- **The agent hears of the order.** When the buyer has paid, `GET` answers `completed` with the `order`, and the agent gets the `order.created` webhook. The order has the source `ucp`.

A link that is expired, canceled or already used shows a page in the layout and language of the shop. A shop with its own checkout (`EnableCheckout: false`) gets the link `/checkout/{sessionId}` instead.

## Security, Signatures, Idempotency & Durable State

[`AgentAuthenticationMiddleware.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Middleware/AgentAuthenticationMiddleware.cs) intercepts `/.well-known/ucp`, `/api/v1/checkout-sessions`, `/api/v1/orders`, `/api/v1/carts`, and `/api/v1/catalog`:

- **Transport & version:** enforces `RequireHttps` (`400 https_required`), `MinimumTlsVersion` (`400 tls_version_unsupported`), and UCP version compatibility (`422 version_unsupported`).
- **RFC 9421 Signatures & RFC 9530 `Content-Digest`:** transactional routes require `UCP-Agent`, `Signature-Input`, `Signature` (rejecting duplicate dictionary labels, IEEE P1363 `r||s` for `ES256`/`ES384`, `Content-Digest: sha-256=...` for bodies, required `x-merchello-store` component whenever `X-Merchello-Store` is present, WBA `tag="web-bot-auth"` RFC 7638 thumbprint binding, multi-signature fallback, rate-limited profile refresh on unknown `kid`), and a valid GUID `Request-Id`. Transactional responses are also RFC 9421 + `Content-Digest` signed.
- **Durable idempotency (`merchelloProtocolIdempotencyRecords`):** `Idempotency-Key` required on all mutating checkout/cart routes (including `/cancel`). Replays return cached responses; payload mismatch or concurrent in-flight keys return `409 idempotency_conflict`; 48h retention.
- **Stateless protocol sessions (`merchelloProtocolSessions`):** no cookies or `HttpContext.Session` — addresses, shipping selections, buyer consent, negotiated capabilities, and terminal snapshots persist in SQLite/SQL Server.
- **Allow-listing & key rotation:** enforces `AllowedAgents` (preserving an explicit empty `[]` list as deny-all and failing closed on settings load errors) and publishes fail-closed cancelable `AgentAuthenticatingNotification` / `AgentAuthenticatedNotification`. [`UcpSigningKeyRotationJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Webhooks/UcpSigningKeyRotationJob.cs) rotates ES256 P-256 keys daily against `SigningKeyRotationDays` (default `90`; `0` disables), retains retired keys for a **7-day grace window**, and prunes expired idempotency/session rows.

## Configuration

- **Backoffice (`Merchello → Store Settings → Integrations → Universal Commerce (UCP)`):** `PublicBaseUrl` (defaults to Store `WebsiteUrl`), `AllowedAgents` (`["*"]`), `WebhookTimeoutSeconds` (`30`, clamped `1–300`), Capabilities & Extensions toggles. Legal URLs (`TermsUrl`, `PrivacyUrl`) are owned in **Merchello → Store Settings → General & Policies → Policies & Legal** and synced automatically.
- **`appsettings.json` (`Merchello:Protocols` → [`ProtocolSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/ProtocolSettings.cs) / [`UcpSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/UcpSettings.cs)):** `ManifestCacheDurationMinutes` (`60`), `RequireHttps` (`true`), `MinimumTlsVersion` (`"1.3"`, accepts `"1.0"`–`"1.3"` / `"tls1.0"`–`"tls1.3"`), `Ucp:Version` (`"2026-08-25"`), `Ucp:SigningKeyRotationDays` (`90`). Supplying `Ucp:AllowedAgents` during pre-DB bootstrap replaces `["*"]` rather than appending. See [Configuration Reference](../getting-started/configuration-reference.md).

## Architecture, Testing & Order Webhooks

- **Adapter framework:** `ExtensionManager` discovers [`ICommerceProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs); [`ICommerceProtocolManager`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolManager.cs) handles discovery, manifest caching, and negotiation.
- **Testing:** `GET /.well-known/ucp-test-agent/{agentId}` (Development only) returns a simulated `v2026-08-25` profile using store signing keys; backoffice flow testing uses `/umbraco/api/v1/ucp-test/*` ([`UcpTestApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpTestApiController.cs), [`IUcpFlowTestService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Services/Interfaces/IUcpFlowTestService.cs)).
- **UCP order webhooks:** separate from standard [outbound webhooks](../webhooks/webhooks-overview.md), [`UcpOrderWebhookHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Handlers/UcpOrderWebhookHandler.cs) (priority `3000`) listens to `ProtocolSessionCompletedNotification` (`order.created`, sent once for each order, whether the agent or the buyer paid), `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, `ShipmentStatusChangedNotification`, `ShipmentSavedNotification`, `PaymentRefundedNotification`, and `PaymentRefundFailedNotification` (a refund, or a part of it, that the gateway reported as failed later) for `Invoice.Source.Type == "ucp"`, maps orders via [`IUcpOrderMapper`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Services/Interfaces/IUcpOrderMapper.cs), and stores the event. When the order is too busy to store the event at once, the event is kept in the database and the job adds the state of the order at that moment and sends it. A new order and a delivered shipment always have the same event ID. The event is then POSTed to the agent's SSRF-validated HTTPS webhook URL as an RFC 9421 + `Content-Digest` signed payload with Standard Webhooks headers (`Webhook-Id`, `Webhook-Timestamp`, `UCP-Agent`). A slow agent does not hold up the shopper or staff. Failed events are retried by [`OutboundDeliveryJob`](../background-jobs/background-jobs.md) with the `Merchello:Webhooks` retry settings: each attempt has the same `Webhook-Id` and a new timestamp and signature. Events of one order arrive in order. After three failed attempts an event gives way to a later event of the same order, which carries the newer state.

## Related Topics

- [Checkout Flow](../checkout/checkout-flow.md) · [Commerce Protocol Adapters](../extending/commerce-protocol-adapters.md)
- [Notification System](../notifications/notification-system.md) · [Outbound Webhooks](../webhooks/webhooks-overview.md) · [Background Jobs](../background-jobs/background-jobs.md)
