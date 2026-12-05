# Universal Commerce Protocol (UCP)

Merchello implements the Universal Commerce Protocol (UCP) through [`UCPProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/UCPProtocolAdapter.cs), enabling AI agents and external platforms to discover store capabilities, manage carts and checkout sessions, complete payments, and track orders via a standard JSON/HTTP contract. Orders created through UCP are tagged with `Invoice.Source.Type = "ucp"`.

!!! warning "Security"
    Enabling UCP exposes transactional endpoints (`/api/v1/checkout-sessions`, `/api/v1/orders`, `/api/v1/carts`) to external agents. Enable only the capabilities you need, keep `RequireHttps: true` in production, and replace `Ucp:AllowedAgents: ["*"]` with an explicit list of allowed agent profile URIs.

## Discovery & Capability Negotiation

[`WellKnownController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/WellKnownController.cs) serves discovery manifests at `GET /.well-known/ucp` (cached per `ManifestCacheDurationMinutes`).

When an agent includes a `UCP-Agent` header, Merchello applies UCP's **server-selects** model and returns only the intersection of store and agent capabilities:

```http
GET /.well-known/ucp
UCP-Agent: profile="https://agent.example.com/.well-known/ucp"
```

### Capabilities & Extensions

| Type | Setting Key | UCP Namespace | Default | Status |
| --- | --- | --- | --- | --- |
| Capability | `Checkout` | `dev.ucp.shopping.checkout` | `true` | Implemented |
| Capability | `Order` | `dev.ucp.shopping.order` | `true` | Implemented |
| Capability | `IdentityLinking` | `dev.ucp.common.identity_linking` | `false` | OAuth metadata endpoint |
| Capability | `Cart` | `dev.ucp.shopping.cart` | `false` | Draft spec (implemented) |
| Capability | `CatalogSearch` | `dev.ucp.shopping.catalog.search` | `false` | Draft placeholder (`400 not_implemented`) |
| Capability | `CatalogLookup` | `dev.ucp.shopping.catalog.lookup` | `false` | Draft placeholder (`400 not_implemented`) |
| Extension | `Discount` | `dev.ucp.shopping.discount` | `true` | Implemented |
| Extension | `Fulfillment` | `dev.ucp.shopping.fulfillment` | `true` | Implemented |
| Extension | `BuyerConsent` | `dev.ucp.shopping.buyer_consent` | `false` | Implemented |
| Extension | `Ap2Mandates` | `dev.ucp.shopping.ap2_mandates` | `false` | Implemented |

When `IdentityLinking` is enabled, `GET /.well-known/oauth-authorization-server` returns RFC 8414 OAuth 2.0 metadata (scope `ucp:scopes:checkout_session`, grants `authorization_code` and `refresh_token`, PKCE `S256`).

## Protocol Endpoints

### Checkout Sessions

Implemented in [`UcpCheckoutSessionsController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCheckoutSessionsController.cs):

| Method | Route | Description |
| --- | --- | --- |
| `POST` | `/api/v1/checkout-sessions` | Create session (accepts optional `cart_id` to convert a cart) |
| `GET` | `/api/v1/checkout-sessions/{sessionId}` | Retrieve session state |
| `PUT` | `/api/v1/checkout-sessions/{sessionId}` | Update items, addresses, fulfillment selection, discounts |
| `POST` | `/api/v1/checkout-sessions/{sessionId}/complete` | Process payment and create order |
| `POST` | `/api/v1/checkout-sessions/{sessionId}/cancel` | Cancel session |

Session `status` values ([`ProtocolSessionStatuses.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Constants/ProtocolSessionStatuses.cs)): `incomplete`, `requires_escalation`, `ready_for_complete`, `complete_in_progress`, `completed`, `canceled`.

### Cart API (Draft) & Orders API

| Controller | Method | Route | Description |
| --- | --- | --- | --- |
| [`UcpCartController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpCartController.cs) | `POST` | `/api/v1/carts` | Create pre-checkout cart |
| `UcpCartController.cs` | `GET` | `/api/v1/carts/{cartId}` | Get cart state |
| `UcpCartController.cs` | `PUT` | `/api/v1/carts/{cartId}` | Replace cart contents/context |
| `UcpCartController.cs` | `POST` | `/api/v1/carts/{cartId}/cancel` | Cancel cart |
| [`UcpOrdersController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpOrdersController.cs) | `GET` | `/api/v1/orders/{orderId}` | Get order details in UCP format |

## Agent Authentication & Signing Keys

[`AgentAuthenticationMiddleware.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Middleware/AgentAuthenticationMiddleware.cs) intercepts `/.well-known/ucp`, `/api/v1/checkout-sessions`, `/api/v1/orders`, and `/api/v1/carts`:

- **Transport checks** — enforces `RequireHttps` (`400 https_required`) and `MinimumTlsVersion` (`400 tls_version_unsupported`), plus protocol version compatibility (`400 version_unsupported`).
- **Required headers on transactional routes** (`/api/v1/checkout-sessions`, `/api/v1/orders`, `/api/v1/carts`):
  - `UCP-Agent` — agent profile URI (missing → `401 missing_ucp_agent`)
  - `Request-Signature` — RFC 7797 detached ES256 JWS verified against the agent's profile signing keys (missing/invalid → `401`)
  - `Request-Id` — valid GUID (missing/invalid → `400`)
  - `Idempotency-Key` — required on `POST /api/v1/checkout-sessions`, `PUT /api/v1/checkout-sessions/{id}`, and `POST /api/v1/checkout-sessions/{id}/complete` (missing → `400`)
- **Allow-listing & hooks** — validates the agent against `AllowedAgents` (DB store settings override `appsettings.json`, matching `"*"`, profile URI prefix, or exact `AgentId`) and publishes `AgentAuthenticatingNotification` (cancelable) / `AgentAuthenticatedNotification`.

ES256 (P-256) signing keys are rotated by [`UcpSigningKeyRotationJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Webhooks/UcpSigningKeyRotationJob.cs) (daily check against `SigningKeyRotationDays`, default `90`; set `0` to disable).

## Configuration

Binds to [`ProtocolSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/ProtocolSettings.cs) / [`UcpSettings`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Models/UcpSettings.cs) under `Merchello:Protocols` (plural):

```json
{
  "Merchello": {
    "Protocols": {
      "ManifestCacheDurationMinutes": 60,
      "PublicBaseUrl": null,
      "RequireHttps": true,
      "MinimumTlsVersion": "1.3",
      "Ucp": {
        "Version": "2026-01-23",
        "AllowedAgents": ["*"],
        "SigningKeyRotationDays": 90,
        "WebhookTimeoutSeconds": 30,
        "Capabilities": {
          "Checkout": true,
          "Order": true,
          "IdentityLinking": false,
          "Cart": false,
          "CatalogSearch": false,
          "CatalogLookup": false
        },
        "Extensions": {
          "Discount": true,
          "Fulfillment": true,
          "BuyerConsent": false,
          "Ap2Mandates": false
        }
      }
    }
  }
}
```

`MinimumTlsVersion` accepts `"1.0"`/`"tls1.0"`, `"1.1"`/`"tls1.1"`, `"1.2"`/`"tls1.2"`, or `"1.3"`/`"tls1.3"`. `PublicBaseUrl` falls back to `MerchelloSettings.Store.WebsiteUrl` when unset.

## Architecture, Testing & Order Webhooks

- **Protocol adapter framework** — `ExtensionManager` discovers [`ICommerceProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs) implementations; [`ICommerceProtocolManager`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolManager.cs) manages discovery, manifest caching, and capability negotiation.
- **Testing endpoints** — `GET /.well-known/ucp-test-agent/{agentId}` returns a simulated agent profile using the store's published signing keys. Backoffice flow testing endpoints live under `/umbraco/api/v1/ucp-test/*` ([`UcpTestApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/UcpTestApiController.cs), backed by [`IUcpFlowTestService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Services/Interfaces/IUcpFlowTestService.cs)).
- **UCP order webhooks** — separate from standard [outbound webhooks](../webhooks/webhooks-overview.md), [`UcpOrderWebhookHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Handlers/UcpOrderWebhookHandler.cs) (priority `3000`) listens to `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, and `ShipmentSavedNotification` (`Delivered`) for `Invoice.Source.Type == "ucp"` invoices. It POSTs ES256-signed payloads (`order.processing`, `order.shipped`, `order.delivered`, `order.cancelled`, `order.updated`) with `Request-Signature`, `X-UCP-Event`, and `X-UCP-Delivery-Id` headers to the agent's HTTPS webhook URL.

## Related Topics

- [Checkout Flow](../checkout/checkout-flow.md)
- [Commerce Protocol Adapters](../extending/commerce-protocol-adapters.md)
- [Notification System](../notifications/notification-system.md) (UCP webhook handler priority `3000`)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
