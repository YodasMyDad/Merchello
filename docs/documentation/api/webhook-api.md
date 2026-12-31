---
description: Reference for Merchello inbound payment and 3PL fulfilment webhooks (including multi-store routes, security, idempotency, retries) and outbound webhook management endpoints.
---

# Webhook API

Webhooks connect Merchello to payment gateways, 3PL fulfilment warehouses, and downstream business systems in real time:

1. **Inbound webhooks:** Asynchronous HTTP callbacks sent *into* Merchello by payment gateways (payment confirmations, refunds, disputes) and 3PL fulfilment providers (order statuses, tracking numbers, stock updates).
2. **Outbound webhooks:** Signed HTTP events pushed *out* of Merchello across **73** subscription topics (including `customer.merged` and zero-PII `customer.erased`) with automatic retries, circuit-breaker auto-disable (`CircuitBreakerFailureThreshold = 10`), HMAC/auth signing, and delivery logs. See [Outbound Webhooks Overview](../webhooks/webhooks-overview.md) for topic catalog, headers, signature verification, `authType` modes, and `Merchello:Webhooks` retry configuration.

---

## Inbound Webhooks

### Payment Webhooks

- **Global / default store:** `POST /umbraco/merchello/webhooks/payments/{providerAlias}` (anonymous, e.g., `/umbraco/merchello/webhooks/payments/stripe`)
- **Multi-store scoped:** `POST /umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}` (resolves `storeKey` and enters `IStoreContext` scope before loading store-specific provider credentials and verifying the signature; returns `404` if the store key is unknown). An archived store still takes events, so refunds, disputes and subscription renewals of what it sold are recorded

Configure the appropriate URL in your [payment provider's](../payments/payment-providers.md) dashboard. [`PaymentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentWebhookController.cs) handles:

- **Rate & size limits:** 60 req/min per provider per IP (`429 Too Many Requests`), 2 MB request body limit (`RequestSizeLimit`).
- **Header hardening:** Strips `X-Merchello-Skip-Validation`, `X-Merchello-Internal-Request-Uri`, and `X-Buckaroo-Request-Uri` from all public HTTP requests so callers cannot smuggle test-bypass or forged URL headers, then injects the authentic server-observed URI into `X-Merchello-Internal-Request-Uri` for providers whose HMAC covers the request URL (e.g., Buckaroo).
- **Payload formats:** Special `application/x-www-form-urlencoded` parsing (`bt_signature` + `bt_payload`) is scoped strictly to `providerAlias == "braintree"`; all other providers (including form-encoded Mollie classic webhooks) receive the raw body untouched for signature verification.
- **Signature validation:** Verified via the provider's `ValidateWebhookAsync()` using the configured webhook secret (`400 Bad Request` on invalid signature).
- **Events for every store with the global account:** The global URL takes events for all stores that use the global settings, and handles each in the store that owns the order or subscription. A store with its own payment account has its own URL.
- **Empty bodies:** Kustom's checkout callback names the order in the URL only. An empty body is refused only when the URL has no query string either.
- **Store isolation & `$0` setup guard:** All other cross-store webhook events whose invoice/transaction belongs to a different store clear their in-flight marker (without marking as permanently processed, so the owning store's endpoint can still handle fan-out webhooks) and return `200 OK` (`Webhook ignored (different store)`). `$0` setup/vault webhooks (such as Stripe `setup_intent.succeeded`) fail closed and are ignored unless the target invoice already has `BalanceDue <= 0`.
- **Idempotency:** Deduplicated in-flight and permanently via `Payment.WebhookEventId` (`EventId` or `{EventType}:{TransactionId}`) and `GetPaymentByTransactionIdAsync()`; duplicates return `200 OK`. A repeat that arrives while the first delivery is still being processed gets **`503 Service Unavailable`** with `Retry-After`, because the first one can still fail.
- **Retry-safe error responses:** Unexpected transient exceptions or failed payment recording clear any in-flight marker and return **`500 Internal Server Error`** so the gateway retries automatically.
- **Event handling (`WebhookEventType`, 15 values):**
  - `PaymentCompleted` (`0`): records payment (honoring `Authorized` vs `Captured`, transitioning authorizations to captured, backfilling async settlement/risk data) and publishes deferred invoice/order notifications.
  - `PaymentFailed` (`1`) / `PaymentCancelled` (`2`): reconciles via `RecordPaymentFailureAsync`.
  - `RefundCompleted` (`3`): reconciles external gateway refunds via `RecordWebhookRefundAsync`.
  - `DisputeOpened` (`4`) / `DisputeResolved` (`5`): reconciles chargebacks via `RecordPaymentDisputeAsync` (`DisputeOpened` places unshipped orders `OnHold`; resolving as `"lost"` records an idempotent negative `PaymentType.Chargeback` ledger debit and updates `InvoicePaymentStatus` to `ChargedBack` or `PartiallyPaid`).
  - `Unknown` (`6`): logged and acknowledged cleanly without mutating state.
  - **Subscription lifecycle (`100`–`107`):** `SubscriptionCreated` (`100`), `SubscriptionRenewed` (`101`), `SubscriptionPaymentFailed` (`102`), `SubscriptionCancelled` (`103`), `SubscriptionPaused` (`104`), `SubscriptionResumed` (`105`), `SubscriptionEnded` (`106`), and `SubscriptionTrialEnding` (`107`) — reconciled idempotently through `ISubscriptionService` (`ProcessRenewalWebhookAsync`, `ProcessPaymentFailedWebhookAsync`, `ProcessStatusWebhookAsync`).

### Fulfilment Webhooks

- **Global / default store:** `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` (anonymous)
- **Multi-store scoped:** `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}/{storeKey}` (resolves `storeKey` into `IStoreContext` before credential lookup and signature verification; `404` if unknown). An archived store still takes events about its orders

[`FulfilmentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/FulfilmentWebhookController.cs) receives 3PL order status, shipment tracking, and inventory callbacks (see [Fulfilment Overview](../fulfilment/fulfilment-overview.md)):

- Enforces **120 req/min** per provider per IP (`429`) and a **2 MB** payload limit, requires the provider to be enabled (`requireEnabled: true`; unknown or disabled providers return **`404 Not Found`**), enables request buffering, and verifies provider signatures (`FulfilmentProviderBase.ValidateWebhookAsync` fails closed by returning `false` unless overridden).
- Enforces atomic idempotency via `IFulfilmentService.TryLogWebhookAsync()` keyed by `webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or SHA-256 payload hash fallback.
- Applies **shipment updates before status updates** so shipment-level stock allocations and `PartiallyShipped` vs `Shipped` transitions commit first (preventing double allocation on partial shipments).
- Every failure after the signature check releases the webhook log and returns **`500 Internal Server Error`** so the 3PL retries. `400` only means an invalid signature, or a provider without webhooks.
- A repeat that arrives while the first delivery is still being processed gets **`503 Service Unavailable`** with `Retry-After`, because the first one can still fail. A delivery that was cut off, for example by a restart, can be processed again after 10 minutes.

!!! tip "Pre-production webhook simulation"
    Both payment and fulfilment provider screens in the backoffice include a **Simulate Webhook** tool to test webhook handling locally without exposing `localhost`.

---

## Outbound Webhook Management API (`/umbraco/api/v1`)

Requires Umbraco backoffice authentication or a scoped M2M Admin API key (same as [Admin API](admin-api.md)) with **`MerchelloAuthorizationPolicies.SettingsRead`** (`Merchello.Settings.Read`) for read routes (`GET`) and **`MerchelloAuthorizationPolicies.SettingsWrite`** (`Merchello.Settings.Write`) for mutations, test sends, pings, retries, and secret rotation. Target URLs are validated against SSRF rules (public HTTP/HTTPS hosts only; `3xx` redirects are not followed). Signing secrets (`32`-byte Base64, returned once on `201 Created`), `authHeaderValue`, and custom headers are encrypted at rest via `IProviderSettingsProtector`. Repeated consecutive delivery failures trip the outbound circuit breaker (`Merchello:Webhooks:CircuitBreakerFailureThreshold`, default **`10`**) and automatically disable the subscription (`isAutoDisabled`, `autoDisabledAtUtc`, `autoDisabledReason`).

| Area | Endpoints (under `/umbraco/api/v1`) | Notes |
| --- | --- | --- |
| **Topics (73)** | `GET /webhooks/topics`, `GET /webhooks/topics/by-category` | Topic catalog (`WebhookTopicDto` with `samplePayload`); `test.ping` is internal-only (`SettingsRead`) |
| **Subscriptions** | `GET /webhooks`, `GET /webhooks/{id}`, `POST /webhooks`, `PUT /webhooks/{id}`, `DELETE /webhooks/{id}` | Paginated query, detail (+ 10 recent deliveries and circuit-breaker status), create (`CreateWebhookSubscriptionDto`, `201` with one-time `secret`), update, delete (abandons queued deliveries) |
| **Testing & Rotation** | `POST /webhooks/ping`, `POST /webhooks/{id}/test`, `POST /webhooks/{id}/regenerate-secret` | Test arbitrary URL (`{ url }`), send `test.ping` with subscription auth/headers, or rotate signing secret (`{ secret }`) (`SettingsWrite`) |
| **Deliveries & Stats** | `GET /webhooks/{id}/deliveries`, `GET /webhooks/deliveries/{id}`, `POST /webhooks/deliveries/{id}/retry`, `GET /webhooks/stats` | Filter by `status`/`statuses` (`0` Pending, `1` Sending, `2` Succeeded, `3` Failed, `4` Retrying, `5` Abandoned), inspect redacted attempt detail (request and response bodies also need `Merchello.Customers.Read`), retry (`409` if `Sending`; `SettingsWrite`), metrics (`?from=&to=`) |

For complete outbound headers (`X-Merchello-Topic`, `X-Merchello-Delivery-Id`, `X-Merchello-Timestamp`, `X-Merchello-Hmac-SHA256`/`512`), `WebhookAuthType` modes (`0`–`5`), HMAC verification code, and `Merchello:Webhooks` retry configuration, see [Outbound Webhooks Overview](../webhooks/webhooks-overview.md).

---

## Related Guides

- [Outbound Webhooks Overview](../webhooks/webhooks-overview.md)
- [Custom Payment Providers](../extending/creating-payment-providers.md)
- [Custom Fulfilment Providers](../extending/creating-fulfilment-providers.md)
- [Admin API Overview](admin-api.md)
