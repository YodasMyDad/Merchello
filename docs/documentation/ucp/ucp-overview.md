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
| Capability | `IdentityLinking` | `dev.ucp.common.identity_linking` | `false` | OAuth 2.0 metadata: `GET /.well-known/oauth-authorization-server` (RFC 8414) & `/.well-known/oauth-protected-resource` (RFC 9728) — scopes `ucp:scopes:checkout_session`, `ucp:scopes:order`; grants `authorization_code`, `refresh_token`; PKCE `S256` |
| Capability | `CatalogSearch` | `dev.ucp.shopping.catalog.search` | `false` | `POST /api/v1/catalog/search` |
| Capability | `CatalogLookup` | `dev.ucp.shopping.catalog.lookup` | `false` | `POST /api/v1/catalog/lookup`, `POST /api/v1/catalog/product` |
| Extension | `Discount` | `dev.ucp.shopping.discount` | `true` | Auto & code discounts, positional JSONPath allocations |
| Extension | `Fulfillment` | `dev.ucp.shopping.fulfillment` | `true` | Multi-group shipping, destinations, live & flat rates |
| Extension | `BuyerConsent` | `dev.ucp.shopping.buyer_consent` | `false` | Business defaults, platform overrides, SMS phone validation |
| Extension | `Ap2Mandates` | `dev.ucp.common.payment.ap2_mandate` | `false` | `merchant_authorization` JCS detached JWS + `checkout_mandate` SD-JWT verification |

## Protocol Endpoints

All discovery and transactional routes enforce the `"ucp"` rate-limit policy (**120 req/min per remote IP** `ucp-ip:{ip}`, queue `10`, never partitioned by `UCP-Agent`) and return structured `{ code, content, continue_url? }` errors.

| Controller | Method & Route | Description |
| --- | --- | --- |
| [`UcpCheckoutSessionsController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCheckoutSessionsController.cs) | `POST /api/v1/checkout-sessions` | Create session (optional `cart_id` for idempotent conversion) |
| `UcpCheckoutSessionsController.cs` | `GET /api/v1/checkout-sessions/{sessionId}` | Retrieve state (including terminal `completed`/`canceled` snapshots) |
| `UcpCheckoutSessionsController.cs` | `PUT /api/v1/checkout-sessions/{sessionId}` | Full replacement of line items, buyer/consent, fulfillment, discounts |
| `UcpCheckoutSessionsController.cs` | `POST /api/v1/checkout-sessions/{sessionId}/complete` | Process `payment.instruments[]`, verify AP2 mandates if negotiated, return Checkout + `order` |
| `UcpCheckoutSessionsController.cs` | `POST /api/v1/checkout-sessions/{sessionId}/cancel` | Cancel session (`status: "canceled"`) |
| [`UcpCartController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCartController.cs) | `POST /api/v1/carts`, `GET`/`PUT /api/v1/carts/{cartId}`, `POST .../cancel` | Pre-checkout cart lifecycle (cancel returns final pre-deletion state) |
| [`UcpOrdersController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpOrdersController.cs) | `GET /api/v1/orders/{orderId}` | UCP order (`line_items`, `fulfillment.expectations`, `fulfillment.events`, `adjustments`, `totals`). When an order holds prices with and without tax, each line also has `item.display_price` and `display_subtotal`: the price as the shopper saw it, in minor units. `item.price` and the line `totals` keep the entered price |
| [`UcpCatalogController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCatalogController.cs) | `POST /api/v1/catalog/search`, `/lookup`, `/product` | Filtered/cursor-paginated search; batch lookup by ID/SKU/handle (max 50) with `inputs` correlation; interactive `selected`/`preferences` variant narrowing |

Session `status` values ([`ProtocolSessionStatuses.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Constants/ProtocolSessionStatuses.cs)): `incomplete`, `requires_escalation`, `ready_for_complete`, `complete_in_progress`, `completed`, `canceled`.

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
- **UCP order webhooks:** separate from standard [outbound webhooks](../webhooks/webhooks-overview.md), [`UcpOrderWebhookHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Handlers/UcpOrderWebhookHandler.cs) (priority `3000`) listens to `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, `ShipmentStatusChangedNotification`, `ShipmentSavedNotification`, and `PaymentRefundedNotification` for `Invoice.Source.Type == "ucp"`, maps orders via [`IUcpOrderMapper`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Services/Interfaces/IUcpOrderMapper.cs), and stores the event. It is then POSTed to the agent's SSRF-validated HTTPS webhook URL as an RFC 9421 + `Content-Digest` signed payload with Standard Webhooks headers (`Webhook-Id`, `Webhook-Timestamp`, `UCP-Agent`). A slow agent does not hold up the shopper or staff. Failed events are retried by [`OutboundDeliveryJob`](../background-jobs/background-jobs.md) with the `Merchello:Webhooks` retry settings: each attempt has the same `Webhook-Id` and a new timestamp and signature. Events of one order arrive in order. After three failed attempts an event gives way to a later event of the same order, which carries the newer state.

## Related Topics

- [Checkout Flow](../checkout/checkout-flow.md) · [Commerce Protocol Adapters](../extending/commerce-protocol-adapters.md)
- [Notification System](../notifications/notification-system.md) · [Outbound Webhooks](../webhooks/webhooks-overview.md) · [Background Jobs](../background-jobs/background-jobs.md)
