---
description: Send signed HTTP webhooks for store events using Merchello's shared outbound delivery queue, signing, and retry pipeline.
---

# Outbound Webhooks

Merchello posts signed JSON (or form-encoded) HTTP webhooks to external endpoints whenever store events fire. Subscriptions are driven by the [notification pipeline](../notifications/notification-system.md) and share the `OutboundDelivery` queue and [`OutboundDeliveryJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/OutboundDeliveryJob.cs) with the [email system](../email/email-overview.md).

## Pipeline

```text
Notification -> WebhookNotificationHandler (priority 2200)
  -> IWebhookService.QueueDeliveryAsync -> persist OutboundDelivery (Pending)
  -> immediate DeliverAsync (atomic Pending/Retrying -> Sending)
  -> WebhookDispatcher.SendAsync -> persist Succeeded / Retrying / Abandoned
  -> OutboundDeliveryJob retries due rows & recovers stale Sending rows
```

- [`WebhookNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Handlers/WebhookNotificationHandler.cs) handles 39 notifications across 11 categories, catching and logging all errors without rethrowing so webhook failures never break the triggering operation.
- Subscriptions match by `Topic` and `IsActive = true`. *(Note: `FilterExpression` is persisted on `WebhookSubscription` and exposed via the API, but is not evaluated during runtime dispatch.)*

## Event Topics (36 Across 11 Categories)

Registered in [`WebhookTopicRegistry`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/WebhookTopicRegistry.cs) with constants in [`Constants.WebhookTopics`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs#L239) (`test.ping` is internal-only for subscription test deliveries).

| Category | Topics |
| --- | --- |
| **Orders** | `order.created`, `order.updated`, `order.status_changed`, `order.cancelled` *(from `InvoiceCancelledNotification`)* |
| **Invoices** | `invoice.created` *(from `InvoiceSavedNotification`)*, `invoice.paid` *(from `PaymentCreatedNotification`)*, `invoice.refunded` *(from `PaymentRefundedNotification`)*, `invoice.deleted` |
| **Products** | `product.created`, `product.updated`, `product.deleted` |
| **Inventory** | `inventory.adjusted`, `inventory.low_stock`, `inventory.reserved`, `inventory.allocated` |
| **Customers** | `customer.created`, `customer.updated` *(from `CustomerSavedNotification`)*, `customer.deleted` |
| **Shipments** | `shipment.created`, `shipment.updated` |
| **Discounts** | `discount.created`, `discount.updated`, `discount.deleted` |
| **Checkout** | `checkout.abandoned`, `checkout.abandoned.first`, `checkout.abandoned.reminder`, `checkout.abandoned.final`, `checkout.recovered`, `checkout.converted` |
| **Baskets** | `basket.created`, `basket.updated` *(from item add/remove/quantity-change & basket clear)* |
| **Digital Products** | `digital.delivered` |
| **Fulfilment** | `fulfilment.submitted`, `fulfilment.failed`, `fulfilment.inventory_updated`, `fulfilment.product_synced` |

## Creating a Subscription

Create subscriptions in the backoffice under **Merchello > Webhooks**, or via the Admin API:

```http
POST /umbraco/api/v1/webhooks
Content-Type: application/json

{
  "name": "Order Created -> ERP",
  "topic": "order.created",
  "targetUrl": "https://my-erp.example.com/webhooks/merchello",
  "authType": 1,
  "timeoutSeconds": 30,
  "headers": {
    "X-Source": "merchello"
  }
}
```

`TimeoutSeconds` is clamped to `1–300` seconds (defaults to `DefaultTimeoutSeconds`).

The `201 Created` response returns the newly generated `secret` **once** so you can store it in your webhook consumer; subsequent `GET` and `PUT` responses omit `secret` (`null`). Rotate the secret anytime via `POST /umbraco/api/v1/webhooks/{id}/regenerate-secret`.

## Payload Envelope & Standard Headers

JSON payloads are wrapped in an envelope (`camelCase` properties):

```json
{
  "id": "0194...",
  "topic": "order.created",
  "timestamp": "2026-01-15T12:00:00Z",
  "api_version": "2024-01",
  "data": { }
}
```

Every delivery includes these headers:

| Header | Value |
| --- | --- |
| `X-Merchello-Topic` | Topic key (e.g., `order.created`) |
| `X-Merchello-Delivery-Id` | `OutboundDelivery.Id` GUID (use for idempotency) |
| `X-Merchello-Timestamp` | Unix timestamp in seconds |
| `User-Agent` | `Merchello-Webhooks/1.0` |

## Authentication & HMAC Verification

| `WebhookAuthType` | Value | Behavior |
| --- | ---: | --- |
| `None` | `0` | No auth header |
| `HmacSha256` *(default)* | `1` | Base64 HMAC-SHA256 in `X-Merchello-Hmac-SHA256` |
| `HmacSha512` | `2` | Base64 HMAC-SHA512 in `X-Merchello-Hmac-SHA512` |
| `BearerToken` | `3` | `Authorization: Bearer {authHeaderValue}` |
| `ApiKey` | `4` | Custom header (`authHeaderName`, default `X-Api-Key`) |
| `BasicAuth` | `5` | `Authorization: Basic {base64(authHeaderValue)}` |

Signatures are computed over the UTF-8 bytes of the raw request body using the subscription's generated 32-byte Base64 secret ([`WebhookDispatcher.AddSignature`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/WebhookDispatcher.cs#L236)). Always compare using constant-time equality:

```csharp
using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
var expected = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody)));
var isValid = CryptographicOperations.FixedTimeEquals(
    Encoding.UTF8.GetBytes(expected),
    Encoding.UTF8.GetBytes(headerValue));
```

Rotate a subscription's secret anytime via `POST /umbraco/api/v1/webhooks/{id}/regenerate-secret`.

!!! note "Encryption at rest"
    Webhook signing secrets (`Secret`), authentication credentials (`AuthHeaderValue`), and custom `Headers` values are encrypted at rest via `IProviderSettingsProtector` (`dp::v1::` using ASP.NET Core Data Protection) with transparent plaintext read fallback for pre-existing rows.

## Delivery, Retries & Security

- **Statuses:** `Pending` (queued), `Sending` (atomically claimed), `Succeeded` (HTTP 2xx), `Failed`, `Retrying` (waiting for `NextRetryUtc`), `Abandoned` (terminal: retries exhausted, payload > `MaxPayloadSizeBytes`, or missing subscription).
- **Retry schedule:** Retries occur while `AttemptNumber < MaxRetries` using `RetryDelaysSeconds` (defaults: `1m, 5m, 15m, 1h, 4h`), then transition to `Abandoned`.
- **Stale recovery:** `OutboundDeliveryJob` processes up to 100 due rows per cycle and requeues `Sending` rows older than `360s` (`300s` max timeout + `60s` grace).
- **Log retention:** Non-active rows (`Succeeded`/`Failed`/`Abandoned`) older than `DeliveryLogRetentionDays` are purged automatically; active rows (`Pending`/`Retrying`/`Sending`) are preserved. Response bodies are truncated to 10,000 characters.
- **SSRF protection:** [`UrlSecurityValidator.TryValidatePublicHttpUrl`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Security/UrlSecurityValidator.cs) runs on create, update, ping, and every delivery attempt, allowing public HTTP/HTTPS URLs and blocking private/internal IP ranges.
- **Timeouts:** The named `Webhooks` `HttpClient` uses `Timeout.InfiniteTimeSpan`; per-subscription `TimeoutSeconds` is enforced via a linked `CancellationTokenSource` (URL ping uses a fixed `10s` timeout).

### Configuration (`Merchello:Webhooks` -> `WebhookSettings`)

Explicitly configuring `RetryDelaysSeconds` in `appsettings.json` cleanly replaces the default array rather than appending to it:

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

## Backoffice API

Requires an authenticated Umbraco backoffice session with **Merchello** section access (`MerchelloAuthorizationPolicies.SectionAccessMerchello`). Source: [WebhooksApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/WebhooksApiController.cs).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/webhooks` | List subscriptions (paginated, filterable by `topic`, `isActive`, `searchTerm`) |
| `GET` | `/umbraco/api/v1/webhooks/{id}` | Subscription detail + 10 most recent deliveries |
| `POST` | `/umbraco/api/v1/webhooks` | Create subscription (returns `secret` once on `201 Created`) |
| `PUT` | `/umbraco/api/v1/webhooks/{id}` | Update subscription |
| `DELETE` | `/umbraco/api/v1/webhooks/{id}` | Delete subscription |
| `POST` | `/umbraco/api/v1/webhooks/{id}/test` | Send a `test.ping` delivery and return response details |
| `POST` | `/umbraco/api/v1/webhooks/{id}/regenerate-secret` | Regenerate HMAC signing secret |
| `GET` | `/umbraco/api/v1/webhooks/topics` | List all 36 topics |
| `GET` | `/umbraco/api/v1/webhooks/topics/by-category` | Topics grouped by category |
| `POST` | `/umbraco/api/v1/webhooks/ping` | Connectivity test (`{ "url": "https://..." }`, `X-Merchello-Topic: ping`) |
| `GET` | `/umbraco/api/v1/webhooks/stats` | Aggregate metrics (`?from=&to=`, success rate, avg response time) |
| `GET` | `/umbraco/api/v1/webhooks/{id}/deliveries` | Delivery history (supports `?status=` or repeated `?statuses=`) |
| `GET` | `/umbraco/api/v1/webhooks/deliveries/{id}` | Full delivery detail (request/response headers & body, duration, attempt) |
| `POST` | `/umbraco/api/v1/webhooks/deliveries/{id}/retry` | Reset to `Pending` and immediately retry delivery |

## Related Topics

- [Notification System](../notifications/notification-system.md)
- [Email System](../email/email-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [UCP Protocol](../ucp/ucp-overview.md) *(uses a separate ES256-signed webhook stream for agents)*
- [Internal Events, Jobs & Caching Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
