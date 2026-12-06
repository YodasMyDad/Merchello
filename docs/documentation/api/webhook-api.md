# Webhook API

Merchello supports two webhook directions:

1. **Inbound webhooks** — Callbacks from payment and 3PL fulfilment providers into Merchello (handled automatically once providers are configured).
2. **Outbound webhooks** — Store events pushed by Merchello to external HTTP endpoints (ERPs, CRMs, Slack, analytics). See also [Outbound Webhooks](../webhooks/webhooks-overview.md).

---

## Inbound Webhooks

### Payment Webhooks

**Route:** `POST /umbraco/merchello/webhooks/payments/{providerAlias}` (anonymous, e.g., `/umbraco/merchello/webhooks/payments/stripe`)

Configure this URL in your [payment provider's](../payments/payment-providers.md) dashboard. Merchello automatically handles:

- **Rate limiting:** 60 requests/minute per provider per IP (`429 Too Many Requests`).
- **Payload formats:** Raw/JSON bodies for most providers and `application/x-www-form-urlencoded` (`bt_signature` + `bt_payload`) for Braintree.
- **Signature validation:** Verified via the provider's `ValidateWebhookAsync` using your configured webhook secret.
- **Idempotency:** Deduplicated in-flight and permanently via `Payment.WebhookEventId` (duplicates return `200`).
- **Event handling (`WebhookEventType`):** `PaymentCompleted` records the payment (if not already present) and publishes deferred invoice/order notifications; `PaymentFailed`, `PaymentCancelled`, `RefundCompleted`, `DisputeOpened`, and `DisputeResolved` are validated, deduplicated, and logged.

### Fulfilment Webhooks

**Route:** `POST /umbraco/merchello/webhooks/fulfilment/{providerKey}` (anonymous)

Receives 3PL order status, shipment tracking, and inventory callbacks (see [Fulfilment Overview](../fulfilment/fulfilment-overview.md)). Merchello validates the provider signature, enforces atomic idempotency via `TryLogWebhookAsync` (keyed by `webhook-id`, `X-Webhook-Id`, `X-Shiphero-Message-ID`, `X-Request-Id`, or a SHA-256 payload hash fallback), and applies status and shipment updates.

> **Tip:** Both payment and fulfilment provider screens in the backoffice include a **Simulate Webhook** tool for pre-production testing.

---

## Outbound Webhooks

**Base URL:** `/umbraco/api/v1`  
**Authentication:** Requires Umbraco backoffice authentication (same as [Admin API](admin-api.md)).  
**Security:** Target URLs are validated against SSRF rules (public HTTP/HTTPS hosts only).

### Topics

Merchello ships with 36 subscription topics across 11 categories (`test.ping` is internal-only).

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/webhooks/topics` | Flat list of `WebhookTopicDto` (`key`, `displayName`, `description`, `category`, `samplePayload`) |
| `GET` | `/webhooks/topics/by-category` | Topics grouped by category (`WebhookTopicCategoryDto[]`) |

### Subscriptions

| Method | Route | Description / Status |
| --- | --- | --- |
| `GET` | `/webhooks` | Paginated list (`topic`, `isActive`, `searchTerm`, `page`, `pageSize`, `sortBy`, `sortDirection`) |
| `GET` | `/webhooks/{id}` | Subscription details plus its 10 most recent deliveries (`WebhookSubscriptionDetailDto`, `404` if missing) |
| `POST` | `/webhooks` | Create subscription (`201 Created` returning `WebhookSubscriptionDto`, `400` on validation error) |
| `PUT` | `/webhooks/{id}` | Update subscription (`UpdateWebhookSubscriptionDto`; `200`, `400`, or `404`) |
| `DELETE` | `/webhooks/{id}` | Delete subscription (`204 No Content` or `404`) |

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

> **Note:** `POST /webhooks` generates a 32-byte Base64 signing secret automatically, but `WebhookSubscriptionDto` does **not** return the secret. Call `POST /webhooks/{id}/regenerate-secret` to retrieve a secret via API.

### Testing & Secret Rotation

| Method | Route | Request / Response |
| --- | --- | --- |
| `POST` | `/webhooks/ping` | Req: `{ "url": "https://example.com/webhooks/test" }` → Res (`200`): `OutboundDeliveryResultDto` (`success`, `statusCode`, `responseBody`, `errorMessage`, `durationMs`) |
| `POST` | `/webhooks/{id}/test` | Sends a sample payload for the subscription's topic → Res (`200`): `OutboundDeliveryResultDto` (includes `deliveryId`), or `404` |
| `POST` | `/webhooks/{id}/regenerate-secret` | Generates a new 32-byte random Base64 secret and invalidates the old one → Res (`200`): `{ "secret": "<base64>" }`, or `404` |

### Outbound Headers & Signature Verification

Every outbound delivery sends:

- `X-Merchello-Topic` — topic key (e.g., `order.created`)
- `X-Merchello-Delivery-Id` — delivery GUID
- `X-Merchello-Timestamp` — Unix timestamp in seconds
- `User-Agent` — `Merchello-Webhooks/1.0`
- `X-Merchello-Hmac-SHA256` or `X-Merchello-Hmac-SHA512` — Base64-encoded HMAC computed over the raw UTF-8 request body using the subscription secret (when HMAC auth is selected)

### Delivery Tracking & Statistics

| Method | Route | Description |
| --- | --- | --- |
| `GET` | `/webhooks/{id}/deliveries` | Paginated delivery log. Filter with `status` or repeated `statuses` (e.g., `?statuses=Pending&statuses=Retrying`), `page`, `pageSize` |
| `GET` | `/webhooks/deliveries/{id}` | Full attempt details including request/response headers and bodies (`OutboundDeliveryDetailDto`, `404` if missing) |
| `POST` | `/webhooks/deliveries/{id}/retry` | Manually re-queue a failed delivery (`200` or `404`) |
| `GET` | `/webhooks/stats` | Delivery metrics (`WebhookStatsDto`); optional `from` and `to` ISO datetime query parameters |

**`OutboundDeliveryStatus` values:** `0` `Pending`, `1` `Sending`, `2` `Succeeded`, `3` `Failed`, `4` `Retrying`, `5` `Abandoned`.

### Retry Configuration

Failed deliveries retry via `OutboundDeliveryJob` using `Merchello:Webhooks` in `appsettings.json` (defaults shown):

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

Deliveries that exhaust `MaxRetries` (default delays: 1m, 5m, 15m, 1h, 4h) or exceed `MaxPayloadSizeBytes` are marked `Abandoned`.
