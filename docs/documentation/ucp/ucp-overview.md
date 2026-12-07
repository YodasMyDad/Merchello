---
description: Expose your Merchello store via the Universal Commerce Protocol (UCP) for AI agents and external commerce platforms.
---

# Universal Commerce Protocol (UCP)

Merchello implements the Universal Commerce Protocol (UCP) **`v2026-08-25`** through [`UCPProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/UCPProtocolAdapter.cs), enabling AI agents and external commerce platforms to discover store capabilities, search and inspect catalogs, manage carts and checkout sessions, complete payments (including AP2 cryptographic mandates), and track orders via a standard JSON/HTTP contract. Orders created through UCP are tagged with `Invoice.Source.Type = "ucp"`.

!!! warning "Security"
    Enabling UCP exposes transactional endpoints (`/api/v1/checkout-sessions`, `/api/v1/orders`, `/api/v1/carts`, `/api/v1/catalog`) to external agents. Enable only the capabilities you need in **Merchello > Settings > UCP**, keep `RequireHttps: true` in production, and replace the default `["*"]` Allowed Agents wildcard with an explicit list of allowed agent profile URIs.

## Discovery & Capability Negotiation

[`WellKnownController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/WellKnownController.cs) serves discovery manifests at `GET /.well-known/ucp` with `Cache-Control` (minimum `max-age=60`), `ETag` (`304 Not Modified`), and `Vary: UCP-Agent`.

Manifests follow the `v2026-08-25` structure:
- Map-of-arrays registries for `ucp.services`, `ucp.capabilities`, and `ucp.payment_handlers`
- Top-level `keys[]` JWK array (RFC 7517 public keys, ES256/P-256)

When an agent includes a `UCP-Agent` header, Merchello applies UCP's **server-selects** model (exact version matching, namespace authority binding, and multi-parent transitive orphan pruning) and returns only the compatible intersection:

```http
GET /.well-known/ucp
UCP-Agent: profile="https://agent.example.com/.well-known/ucp", version="2026-08-25"
```

### Capabilities & Extensions

| Type | Setting Key | UCP Namespace | Default | Status |
| --- | --- | --- | --- | --- |
| Capability | `Checkout` | `dev.ucp.shopping.checkout` | `true` | Implemented |
| Capability | `Order` | `dev.ucp.shopping.order` | `true` | Implemented |
| Capability | `Cart` | `dev.ucp.shopping.cart` | `false` | Implemented (including idempotent `cart_id` conversion) |
| Capability | `IdentityLinking` | `dev.ucp.common.identity_linking` | `false` | OAuth 2.0 metadata (`oauth-authorization-server` & `oauth-protected-resource`) |
| Capability | `CatalogSearch` | `dev.ucp.shopping.catalog.search` | `false` | Implemented (`POST /api/v1/catalog/search`) |
| Capability | `CatalogLookup` | `dev.ucp.shopping.catalog.lookup` | `false` | Implemented (`POST /api/v1/catalog/lookup`, `POST /api/v1/catalog/product`) |
| Extension | `Discount` | `dev.ucp.shopping.discount` | `true` | Implemented (auto & code discounts, positional JSONPath allocations) |
| Extension | `Fulfillment` | `dev.ucp.shopping.fulfillment` | `true` | Implemented (multi-group shipping, destinations, live & flat rates) |
| Extension | `BuyerConsent` | `dev.ucp.shopping.buyer_consent` | `false` | Implemented (business defaults, platform overrides, SMS phone validation) |
| Extension | `Ap2Mandates` | `dev.ucp.common.payment.ap2_mandate` | `false` | Implemented (`merchant_authorization` JCS detached JWS + `checkout_mandate` SD-JWT verification) |

When `IdentityLinking` is enabled, `GET /.well-known/oauth-authorization-server` (RFC 8414) and `GET /.well-known/oauth-protected-resource` (RFC 9728) return OAuth 2.0 metadata advertising scopes `ucp:scopes:checkout_session` and `ucp:scopes:order`, grants `authorization_code` and `refresh_token`, and PKCE `S256`.

## Protocol Endpoints

All discovery and transactional endpoints are rate-limited (`"ucp"` policy, **120 requests/minute per remote IP** `ucp-ip:{ip}`, queue 10, never partitioned by the caller-supplied `UCP-Agent` header) and return structured `{ code, content, continue_url? }` error responses.

### Checkout Sessions

Implemented in [`UcpCheckoutSessionsController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCheckoutSessionsController.cs):

| Method | Route | Description |
| --- | --- | --- |
| `POST` | `/api/v1/checkout-sessions` | Create session (accepts optional `cart_id` for idempotent cart conversion) |
| `GET` | `/api/v1/checkout-sessions/{sessionId}` | Retrieve session state (including terminal `completed`/`canceled` snapshots) |
| `PUT` | `/api/v1/checkout-sessions/{sessionId}` | Full replacement of line items, buyer/consent, fulfillment, and discounts |
| `POST` | `/api/v1/checkout-sessions/{sessionId}/complete` | Process payment (`payment.instruments[]`), verify AP2 mandates if negotiated, and return full Checkout object with `order` |
| `POST` | `/api/v1/checkout-sessions/{sessionId}/cancel` | Cancel session and return full Checkout object (`status: "canceled"`) |

Session `status` values ([`ProtocolSessionStatuses.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Constants/ProtocolSessionStatuses.cs)): `incomplete`, `requires_escalation`, `ready_for_complete`, `complete_in_progress`, `completed`, `canceled`.

### Cart, Orders & Catalog APIs

| Controller | Method | Route | Description |
| --- | --- | --- | --- |
| [`UcpCartController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCartController.cs) | `POST` | `/api/v1/carts` | Create pre-checkout cart |
| `UcpCartController.cs` | `GET` | `/api/v1/carts/{cartId}` | Get cart state |
| `UcpCartController.cs` | `PUT` | `/api/v1/carts/{cartId}` | Replace cart contents/context |
| `UcpCartController.cs` | `POST` | `/api/v1/carts/{cartId}/cancel` | Cancel cart (returns final pre-deletion Cart state) |
| [`UcpOrdersController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpOrdersController.cs) | `GET` | `/api/v1/orders/{orderId}` | Get UCP order (`line_items`, `fulfillment.expectations`, `fulfillment.events`, `adjustments`, `totals`) |
| [`UcpCatalogController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCatalogController.cs) | `POST` | `/api/v1/catalog/search` | Search products with filters, sorting, and cursor pagination |
| `UcpCatalogController.cs` | `POST` | `/api/v1/catalog/lookup` | Batch lookup by product ID, SKU, or handle (max 50 IDs) with `inputs` correlation |
| `UcpCatalogController.cs` | `POST` | `/api/v1/catalog/product` | Retrieve interactive product details with `selected`/`preferences` variant narrowing |

## Security, Signatures, Idempotency & Durable State

[`AgentAuthenticationMiddleware.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Middleware/AgentAuthenticationMiddleware.cs) intercepts `/.well-known/ucp`, `/api/v1/checkout-sessions`, `/api/v1/orders`, `/api/v1/carts`, and `/api/v1/catalog`:

- **Transport & version checks:** enforces `RequireHttps` (`400 https_required`), `MinimumTlsVersion` (`400 tls_version_unsupported`), and UCP version compatibility (`422 version_unsupported`).
- **RFC 9421 HTTP Message Signatures & RFC 9530 `Content-Digest`:** transactional routes require `UCP-Agent`, `Signature-Input`, `Signature` (raw IEEE P1363 `r||s` for `ES256`/`ES384`, plus `Content-Digest: sha-256=...` for requests with bodies, WBA `tag="web-bot-auth"` RFC 7638 thumbprint binding, multi-signature fallback, and rate-limited profile refresh on unknown `kid`), and a valid GUID `Request-Id`. Transactional responses are also signed with RFC 9421 + `Content-Digest`.
- **Durable Idempotency (`merchelloProtocolIdempotencyRecords`):** `Idempotency-Key` is required on all mutating checkout and cart endpoints (including `/cancel`). Replays return the cached response; mismatched payloads or concurrent in-flight keys return `409 idempotency_conflict`; records are retained for 48 hours.
- **Stateless Durable Protocol Sessions (`merchelloProtocolSessions`):** UCP requests do not rely on browser cookies or `HttpContext.Session`. Checkout session state (addresses, shipping selections, buyer consent, negotiated capabilities, and terminal snapshots) is persisted durably in SQLite/SQL Server and bound cleanly per request.
- **Allow-listing & hooks:** validates agents against `AllowedAgents` configured in **Merchello > Settings > UCP** and publishes `AgentAuthenticatingNotification` (cancelable) / `AgentAuthenticatedNotification`.

ES256 (P-256) signing keys are rotated by [`UcpSigningKeyRotationJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Webhooks/UcpSigningKeyRotationJob.cs) (daily check against `SigningKeyRotationDays`, default `90`; set `0` to disable), keeping retired keys in a **7-day grace window** per spec and pruning expired idempotency records and stale protocol sessions.

## Configuration

UCP follows Merchello's single-owner configuration model:

1. **Backoffice (`Merchello > Settings > UCP`): Merchant & Capability Settings**
   - **Public Base URL** (`PublicBaseUrl`, falls back to your Store `WebsiteUrl` when blank)
   - **Allowed Agents** (`AllowedAgents`, default `["*"]`; restrict in production)
   - **Webhook Timeout Seconds** (`WebhookTimeoutSeconds`, default `30`, clamped `1–300`)
   - **Capabilities** (`Checkout: true`, `Order: true`, `Cart: false`, `IdentityLinking: false`, `CatalogSearch: false`, `CatalogLookup: false`)
   - **Extensions** (`Discount: true`, `Fulfillment: true`, `BuyerConsent: false`, `Ap2Mandates: false`)
   - **Legal URLs (`TermsUrl` and `PrivacyUrl`):** Managed once under **Merchello > Settings > Policies** and automatically synced into UCP sessions (not duplicated in the UCP tab).

2. **`appsettings.json` (`Merchello:Protocols`): Infrastructure & Transport Settings Only**

Binds to [`ProtocolSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/ProtocolSettings.cs) / [`UcpSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/UcpSettings.cs):

```json
{
  "Merchello": {
    "Protocols": {
      "ManifestCacheDurationMinutes": 60,
      "RequireHttps": true,
      "MinimumTlsVersion": "1.3",
      "Ucp": {
        "Version": "2026-08-25",
        "SigningKeyRotationDays": 90
      }
    }
  }
}
```

`MinimumTlsVersion` accepts `"1.0"`/`"tls1.0"`, `"1.1"`/`"tls1.1"`, `"1.2"`/`"tls1.2"`, or `"1.3"`/`"tls1.3"`. If `Ucp:AllowedAgents` is supplied during initial pre-DB bootstrap, Merchello replaces the default `["*"]` array cleanly rather than appending to it.

## Architecture, Testing & Order Webhooks

- **Protocol adapter framework:** `ExtensionManager` discovers [`ICommerceProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs) implementations; [`ICommerceProtocolManager`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolManager.cs) manages discovery, manifest caching, and capability negotiation.
- **Testing endpoints:** `GET /.well-known/ucp-test-agent/{agentId}` (Development environment only) returns a simulated `v2026-08-25` agent profile using the store's published signing keys. Backoffice flow testing endpoints live under `/umbraco/api/v1/ucp-test/*` ([`UcpTestApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpTestApiController.cs), backed by [`IUcpFlowTestService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Services/Interfaces/IUcpFlowTestService.cs)).
- **UCP order webhooks:** separate from standard [outbound webhooks](../webhooks/webhooks-overview.md), [`UcpOrderWebhookHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Handlers/UcpOrderWebhookHandler.cs) (priority `3000`) listens to `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, `ShipmentStatusChangedNotification`, `ShipmentSavedNotification`, and `PaymentRefundedNotification` for `Invoice.Source.Type == "ucp"` invoices. It maps orders via the shared [`IUcpOrderMapper`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Services/Interfaces/IUcpOrderMapper.cs) and POSTs RFC 9421 + `Content-Digest` signed payloads with Standard Webhooks headers (`Webhook-Id`, `Webhook-Timestamp`, `UCP-Agent`) and bounded transient retries to the agent's SSRF-validated HTTPS webhook URL.

## Related Topics

- [Checkout Flow](../checkout/checkout-flow.md)
- [Commerce Protocol Adapters](../extending/commerce-protocol-adapters.md)
- [Notification System](../notifications/notification-system.md) (UCP webhook handler priority `3000`)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
