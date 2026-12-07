---
description: Reference for Merchello inbound payment and 3PL fulfilment webhooks (security, idempotency, retries) and outbound webhook subscription, signing, and delivery management APIs.
---

# Webhook API

Webhooks connect Merchello to external payment gateways, 3PL fulfilment warehouses, and downstream business systems in real time without polling. Merchello handles two distinct webhook directions:

1. **Inbound webhooks:** Asynchronous HTTP callbacks sent *into* Merchello by payment gateways (payment confirmations, refunds, disputes) and 3PL fulfilment providers (order statuses, tracking numbers, stock updates).
2. **Outbound webhooks:** Signed HTTP events pushed *out* of Merchello to your external endpoints (ERPs, CRMs, Slack, analytics pipelines) with automatic retries and delivery logs. See also [Outbound Webhooks](../webhooks/webhooks-overview.md).

---

## Inbound Webhooks

### Payment Webhooks

**Route:** `POST /umbraco/merchello/webhooks/payments/{providerAlias}` (anonymous, e.g., `/umbraco/merchello/webhooks/payments/stripe`)

Configure this URL in your [payment provider's](../payments/payment-providers.md) dashboard. [`PaymentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentWebhookController.cs) automatically handles:

- **Rate limiting & size limits:** 60 requests/minute per provider per IP (`429 Too Many Requests`), with a 2 MB request body limit (`RequestSizeLimit`).
- **Header hardening:** Strips `X-Merchello-Skip-Validation` from all inbound public HTTP requests so untrusted callers can never smuggle internal simulation/test-bypass headers.
- **Payload formats:** Special `application/x-www-form-urlencoded` parsing (`bt_signature` + `bt_payload`) is scoped strictly to `providerAlias == "braintree"`. All other providers, including form-encoded Mollie classic webhooks, receive the raw request body untouched so provider signature verification and parsing work accurately.
- **Signature validation:** Verified via the provider's `ValidateWebhookAsync()` using your configured webhook secret (`400 Bad Request` on invalid signature).
- **Idempotency:** Deduplicated in-flight and permanently via `Payment.WebhookEventId` (derived from `EventId` or `{EventType}:{TransactionId}`) and `GetPaymentByTransactionIdAsync()`; duplicates return `200 OK`.
- **Retry-safe error responses:** If provider processing throws an unexpected transient exception or recording a confirmed payment fails transiently, Merchello clears any in-flight processing marker and returns **`500 Internal Server Error`** so the gateway retries delivery automatically.
- **Event handling (`WebhookEventType`):** `PaymentCompleted` records the payment (honoring `Authorized` vs `Captured`, transitioning authorizations to captured, and backfilling async settlement/risk data) and publishes deferred invoice/order notifications; `PaymentFailed` and `PaymentCancelled` reconcile via `RecordPaymentFailureAsync`; `RefundCompleted` reconciles external gateway refunds via `RecordWebhookRefundAsync`; and `DisputeOpened` / `DisputeResolved` reconcile chargebacks via `RecordPaymentDisputeAsync` (automatically placing unshipped orders `OnHold` on dispute open).

### Fulfilment Webhooks

**Route:** `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` (anonymous)

Receives 3PL order status, shipment tracking, and inventory callbacks (see [Fulfilment Overview](../fulfilment/fulfilment-overview.md)). Merchello enforces per-provider per-IP rate limiting (120 requests/minute, `429 Too Many Requests`) and a 2 MB request body limit, enables request buffering, validates the provider signature, enforces atomic idempotency via `TryLogWebhookAsync` (keyed by `webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or a SHA-256 payload hash fallback), and applies status and shipment updates. Transient processing exceptions or failed status/shipment updates release the webhook log and return `500 Internal Server Error` so the 3PL retries delivery automatically.

!!! tip "Pre-production webhook simulation"
    Both payment and fulfilment provider screens in the backoffice include a **Simulate Webhook** tool so you can test webhook handling locally without exposing localhost to the internet.

---

## Outbound Webhooks

**Base URL:** `/umbraco/api/v1`  
**Authentication:** Requires Umbraco backoffice authentication (same as [Admin API](admin-api.md)).  
**Security:** Target URLs are validated against SSRF rules (public HTTP/HTTPS hosts only).

### Topics

Merchello ships with 39 subscription topics across 11 categories (including `customer.merged` and zero-PII `customer.erased`; `test.ping` is internal-only). Every topic includes a JSON `samplePayload`.

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/webhooks/topics` | Flat list of `WebhookTopicDto` (`key`, `displayName`, `description`, `category`, `samplePayload`) |
| `GET` | `/webhooks/topics/by-category` | Topics grouped by category (`WebhookTopicCategoryDto[]`) |

### Subscriptions

| Method | Route | Description / Status |
| --- | --- | --- |
| `GET` | `/webhooks` | Paginated list (`topic`, `isActive`, `searchTerm`, `page`, `pageSize`, `sortBy`, `sortDirection`) |
| `GET` | `/webhooks/{id}` | Subscription details (`hasAuthHeaderValue`, `headers`) plus its 10 most recent deliveries (`WebhookSubscriptionDetailDto`, `404` if missing) |
| `POST` | `/webhooks` | Create subscription (`201 Created` returning `WebhookSubscriptionDto` with one-time `secret`, `400` on validation error) |
| `PUT` | `/webhooks/{id}` | Update subscription (`UpdateWebhookSubscriptionDto`; `200`, `400`, or `404`) |
| `DELETE` | `/webhooks/{id}` | Delete subscription and abandon queued pending/retrying deliveries (`204 No Content` or `404`) |

**Create request (`CreateWebhookSubscriptionDto`):**

```json
{
  "name": "Order Notifications",
  "topic": "order.created",
  "targetUrl": "https://example.com/webhooks/orders",
  "authType": 1,
  "authHeaderName": null,
  "authHeaderValue": null,
  "timeoutSeconds": 30,
  "filterExpression": null,
  "headers": {}
}
```

**`authType` (`WebhookAuthType`) integer values:**

| Value | Name | Header / Behavior |
| --- | --- | --- |
| `0` | `None` | No authentication |
| `1` | `HmacSha256` | Default (recommended). Base64 HMAC-SHA256 in `X-Merchello-Hmac-SHA256` |
| `2` | `HmacSha512` | Base64 HMAC-SHA512 in `X-Merchello-Hmac-SHA512` |
| `3` | `BearerToken` | `Authorization: Bearer <authHeaderValue>` |
| `4` | `ApiKey` | Custom header (`authHeaderName`, defaults to `X-Api-Key`) with `authHeaderValue` |
| `5` | `BasicAuth` | `Authorization: Basic <base64(authHeaderValue)>` |

!!! note "Signing Secret Security & Storage"
    `POST /webhooks` generates a 32-byte Base64 signing secret automatically and returns it once in the `secret` property of the `201 Created` response (`secret` is omitted/`null` on subsequent list/update calls). Signing secrets, `authHeaderValue`, and custom header values are encrypted at rest via `IProviderSettingsProtector` (`dp::v1::` using ASP.NET Core Data Protection, with transparent plaintext read fallback for pre-existing rows). Call `POST /webhooks/{id}/regenerate-secret` anytime to rotate the secret.

### Testing & Secret Rotation

| Method | Route | Request / Response |
| --- | --- | --- |
| `POST` | `/webhooks/ping` | Req: `{ "url": "https://example.com/webhooks/test" }` → Res (`200`): `OutboundDeliveryResultDto` (`success`, `statusCode`, `responseBody`, `errorMessage`, `durationMs`) |
| `POST` | `/webhooks/{id}/test` | Sends a `test.ping` delivery using the subscription's auth and custom headers (does not auto-retry on failure) → Res (`200`): `OutboundDeliveryResultDto` (includes `deliveryId`), or `404` |
| `POST` | `/webhooks/{id}/regenerate-secret` | Generates a new 32-byte random Base64 secret and invalidates the old one → Res (`200`): `{ "secret": "<base64>" }`, or `404` |

### Outbound Headers & Signature Verification

Every outbound delivery sends:

- `X-Merchello-Topic`: topic key (e.g., `order.created`)
- `X-Merchello-Delivery-Id`: delivery GUID
- `X-Merchello-Timestamp`: Unix timestamp in seconds
- `User-Agent`: `Merchello-Webhooks/1.0`
- `X-Merchello-Hmac-SHA256` or `X-Merchello-Hmac-SHA512`: Base64-encoded HMAC computed over the raw UTF-8 request body using the subscription secret (when HMAC auth is selected)

### Delivery Tracking & Statistics

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/webhooks/{id}/deliveries` | Paginated delivery log. Filter with `status` or repeated `statuses` (e.g., `?statuses=Pending&statuses=Sending&statuses=Retrying`), `page`, `pageSize` |
| `GET` | `/webhooks/deliveries/{id}` | Full webhook attempt details including redacted request headers, response headers/body, `dateSent`, and `nextRetryUtc` (`OutboundDeliveryDetailDto`, `404` if missing or non-webhook) |
| `POST` | `/webhooks/deliveries/{id}/retry` | Manually reset and immediately retry a webhook delivery (`200`, `404`, or `409 Conflict` if currently `Sending`) |
| `GET` | `/webhooks/stats` | Delivery metrics (`WebhookStatsDto`); optional `from` and `to` ISO datetime query parameters |

**`OutboundDeliveryStatus` values:** `0` `Pending`, `1` `Sending`, `2` `Succeeded`, `3` `Failed`, `4` `Retrying`, `5` `Abandoned`.

### Retry Configuration

Failed deliveries retry via `OutboundDeliveryJob` using `Merchello:Webhooks` in `appsettings.json` (defaults shown; configuring `RetryDelaysSeconds` cleanly replaces the default array rather than appending):

```json
{
  "Merchello": {
    "Webhooks": {
      "MaxRetries": 5,
      "RetryDelaysSeconds": [60, 300, 900, 3600, 14400],
      "DeliveryIntervalSeconds": 10,
      "DefaultTimeoutSeconds": 30,
      "MaxPayloadSizeBytes": 1000000,
      "DeliveryLogRetentionDays": 30
    }
  }
}
```

Deliveries that exhaust `MaxRetries` (total attempts; default delays: 1m, 5m, 15m, 1h, 4h, honoring `Retry-After` on `429`/`503`) or exceed `MaxPayloadSizeBytes` are marked `Abandoned`. Redirects (`3xx`) are not followed for SSRF security.

---

## Related Guides

- [Outbound Webhooks Overview](../webhooks/webhooks-overview.md)
- [Custom Payment Providers](../extending/creating-payment-providers.md)
- [Custom Fulfilment Providers](../extending/creating-fulfilment-providers.md)
- [Admin API Overview](admin-api.md)
