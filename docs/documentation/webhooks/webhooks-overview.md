---
description: Send signed HTTP webhooks for store events using Merchello's shared outbound delivery queue, signing, and retry pipeline.
---

# Outbound Webhooks

Merchello posts signed JSON (or form-encoded) HTTP webhooks to external endpoints whenever store events fire. Subscriptions are driven by the [notification pipeline](../notifications/notification-system.md) and share the `OutboundDelivery` queue and [`OutboundDeliveryJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/OutboundDeliveryJob.cs) with the [email system](../email/email-overview.md).

!!! tip "Need multi-step branching, delays, or human approvals?"
    Outbound webhooks excel at simple, signed HTTP push notifications. For visual multi-step commerce workflows (order review approvals, conditional branching, single-use coupon generation, scheduled digests, or Slack/CRM/ERP orchestration), install [`Umbraco.Community.Merchello.Automate`](../automation/index.md).

## Pipeline

```text
Notification -> WebhookNotificationHandler (priority 2200)
  -> IWebhookService.QueueDeliveryAsync -> persist all OutboundDelivery rows (Pending)
  -> bounded immediate DeliverAsync (atomic Pending/Retrying -> Sending)
  -> WebhookDispatcher.SendAsync -> persist Succeeded / Retrying / Failed / Abandoned
  -> OutboundDeliveryJob retries due rows & recovers stale Sending rows
```

- [`WebhookNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Handlers/WebhookNotificationHandler.cs) handles 42 notifications across 11 categories, catching and logging all errors without rethrowing so webhook failures never break the triggering operation.
- Subscriptions match by `Topic` and `IsActive = true`. *(Note: `FilterExpression` is persisted on `WebhookSubscription` and exposed via the API, but is not evaluated during runtime dispatch.)*
- `QueueDeliveryAsync` persists delivery rows for every matching active subscription before attempting bounded inline HTTP delivery (5-second shared inline budget). If a subscriber configured with a longer `TimeoutSeconds` exceeds the 5-second inline budget, the delivery is cleanly requeued to `Pending` without burning an attempt so `OutboundDeliveryJob` executes it with the subscription's full configured timeout.

## Event Topics (39 Across 11 Categories)

Registered in [`WebhookTopicRegistry`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/WebhookTopicRegistry.cs) (each with a `samplePayload`) with constants in [`Constants.WebhookTopics`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs) (`test.ping` is internal-only for subscription test deliveries).

| Category | Topics |
| --- | --- |
| **Orders** | `order.created`, `order.updated`, `order.status_changed`, `order.cancelled` *(from `InvoiceCancelledNotification`)* |
| **Invoices** | `invoice.created` *(from `InvoiceSavedNotification`)*, `invoice.paid` *(from `PaymentCreatedNotification`)*, `invoice.refunded` *(from `PaymentRefundedNotification`)*, `invoice.deleted` |
| **Products** | `product.created`, `product.updated`, `product.deleted` |
| **Inventory** | `inventory.adjusted`, `inventory.low_stock`, `inventory.reserved`, `inventory.allocated` |
| **Customers** | `customer.created`, `customer.updated` *(from `CustomerSavedNotification`)*, `customer.deleted`, `customer.merged` *(from `CustomersMergedNotification`)*, `customer.erased` *(zero-PII GDPR erasure event from `CustomerErasedNotification`)* |
| **Shipments** | `shipment.created`, `shipment.updated`, `shipment.status_changed` *(from `ShipmentStatusChangedNotification`)* |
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

- `TimeoutSeconds` is clamped to `1–300` seconds (defaults to `DefaultTimeoutSeconds`).
- Custom `headers` are validated against HTTP header token rules, CRLF control characters, and reserved headers (`Host`, `Content-Length`, `Transfer-Encoding`, `Content-Type`, and `X-Merchello-*`), and can be managed in both the backoffice UI and the API.
- The `201 Created` response (and the backoffice creation dialog) displays the newly generated HMAC `secret` **once** so you can store it in your webhook consumer; subsequent `GET` and `PUT` responses omit `secret` (`null`). Rotate the secret anytime via `POST /umbraco/api/v1/webhooks/{id}/regenerate-secret`.

## Payload Envelope & Standard Headers

JSON payloads are wrapped in an envelope (`camelCase` properties, except `api_version`):

```json
{
  "id": "0194f2b0-0000-7000-8000-000000000001",
  "topic": "order.created",
  "timestamp": "2026-01-15T12:00:00Z",
  "api_version": "2024-01",
  "data": { }
}
```

Every delivery includes these headers:

| Header | Value |
| --- | --- |
| `X-Merchello-Topic` | Topic key (e.g., `order.created`, `shipment.status_changed`, or `test.ping`) |
| `X-Merchello-Delivery-Id` | `OutboundDelivery.Id` GUID (use for idempotency) |
| `X-Merchello-Timestamp` | Unix timestamp in seconds (UTC) |
| `User-Agent` | `Merchello-Webhooks/1.0` |

Sent request headers (with `Authorization`, API key, and custom header values redacted as `[REDACTED]`) and full response headers are persisted on each delivery for troubleshooting in **Delivery Details**.

## Authentication & HMAC Verification

| `WebhookAuthType` | Value | Behavior |
| --- | ---: | --- |
| `None` | `0` | No auth header |
| `HmacSha256` *(default)* | `1` | Base64 HMAC-SHA256 in `X-Merchello-Hmac-SHA256` |
| `HmacSha512` | `2` | Base64 HMAC-SHA512 in `X-Merchello-Hmac-SHA512` |
| `BearerToken` | `3` | `Authorization: Bearer {authHeaderValue}` |
| `ApiKey` | `4` | Custom header (`authHeaderName`, defaults to `X-Api-Key`) |
| `BasicAuth` | `5` | `Authorization: Basic {base64(authHeaderValue)}` |

Signatures are computed over the exact UTF-8 bytes of the raw request body using the subscription's generated 32-byte Base64 secret ([`WebhookDispatcher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/WebhookDispatcher.cs)). If a required signing secret or credential is missing or cannot be decrypted, delivery fails closed without sending an unsigned request. Always compare signatures using constant-time equality:

```csharp
using System.Security.Cryptography;
using System.Text;

public static bool VerifyWebhook(byte[] rawBody, string? signature, string secret)
{
    if (string.IsNullOrEmpty(signature))
        return false;

    var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), rawBody);
    var expected = Convert.ToBase64String(hash);

    var sigBytes = Encoding.UTF8.GetBytes(signature);
    var expectedBytes = Encoding.UTF8.GetBytes(expected);

    return sigBytes.Length == expectedBytes.Length &&
           CryptographicOperations.FixedTimeEquals(sigBytes, expectedBytes);
}
```

Rotate a subscription's secret anytime via `POST /umbraco/api/v1/webhooks/{id}/regenerate-secret`.

!!! note "Encryption at rest"
    Webhook signing secrets (`Secret`), authentication credentials (`AuthHeaderValue`), and custom `Headers` values are encrypted at rest via `IProviderSettingsProtector` (`dp::v1::` using ASP.NET Core Data Protection) with transparent plaintext read fallback for pre-existing rows. Ensure ASP.NET Core Data Protection keys are persisted across restarts and multi-node deployments.

## Delivery, Retries & Security

- **Statuses:** `Pending` (queued), `Sending` (atomically claimed), `Succeeded` (HTTP 2xx), `Failed` (terminal failure on `test.ping` deliveries), `Retrying` (waiting for `NextRetryUtc`), `Abandoned` (terminal: retries exhausted, payload > `MaxPayloadSizeBytes`, or subscription deleted/missing).
- **Retry schedule:** Retries occur while `AttemptNumber < MaxRetries` (total attempts, default `5` = 1 initial + 4 retries) using `RetryDelaysSeconds` (defaults: `1m, 5m, 15m, 1h, 4h`), then transition to `Abandoned`. When a receiver responds with `429 Too Many Requests` or `503 Service Unavailable` and a `Retry-After` header, Merchello honors the longer delay (up to 4 hours). Manual `test.ping` deliveries never auto-retry on failure.
- **Manual retries:** Failed, Abandoned, and Retrying deliveries can be retried immediately from the backoffice or API, using the subscription's latest target URL, authentication, and headers.
- **Stale recovery & cleanup:** `OutboundDeliveryJob` processes up to 100 due webhook rows per cycle (isolated from email retry failures), requeues `Sending` rows older than `360s` (`300s` max timeout + `60s` grace), and purges non-active rows (`Succeeded`/`Failed`/`Abandoned`) older than `DeliveryLogRetentionDays` on an hourly cadence while preserving active rows (`Pending`/`Retrying`/`Sending`). Response bodies are bounded to 10,000 bytes/characters.
- **SSRF & redirect protection:** [`UrlSecurityValidator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Security/UrlSecurityValidator.cs) runs on create, update, ping, and every delivery attempt, and the named `Webhooks` `HttpClient` uses `CreateSafeSocketsHttpHandler()` (`AllowAutoRedirect = false` + connect-time IP validation) to prevent DNS rebinding and redirect SSRF. Configure the exact final HTTPS URL because `3xx` redirects are not followed.
- **Timeouts:** The named `Webhooks` `HttpClient` uses `Timeout.InfiniteTimeSpan`; per-subscription `TimeoutSeconds` (`1–300`) is enforced via a linked `CancellationTokenSource` (URL ping uses a fixed `10s` timeout).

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

Requires an authenticated Umbraco backoffice session with **Merchello** section access (`MerchelloAuthorizationPolicies.SectionAccessMerchello`) and `Merchello.Settings.Read` (for read endpoints) or `Merchello.Settings.Write` (for create/update/delete/test/retry endpoints). Source: [WebhooksApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/WebhooksApiController.cs).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/webhooks` | List subscriptions (paginated, filterable by `topic`, `isActive`, `searchTerm`) |
| `GET` | `/umbraco/api/v1/webhooks/{id}` | Subscription detail (`hasAuthHeaderValue`, `headers`) + 10 most recent deliveries |
| `POST` | `/umbraco/api/v1/webhooks` | Create subscription (returns `secret` once on `201 Created`) |
| `PUT` | `/umbraco/api/v1/webhooks/{id}` | Update subscription |
| `DELETE` | `/umbraco/api/v1/webhooks/{id}` | Delete subscription (abandons queued pending/retrying deliveries) |
| `POST` | `/umbraco/api/v1/webhooks/{id}/test` | Send a `test.ping` delivery (no auto-retry on failure) and return response details |
| `POST` | `/umbraco/api/v1/webhooks/{id}/regenerate-secret` | Regenerate HMAC signing secret |
| `GET` | `/umbraco/api/v1/webhooks/topics` | List all 39 topics with `samplePayload` |
| `GET` | `/umbraco/api/v1/webhooks/topics/by-category` | Topics grouped by category |
| `POST` | `/umbraco/api/v1/webhooks/ping` | Connectivity test (`{ "url": "https://..." }`, `X-Merchello-Topic: ping`) |
| `GET` | `/umbraco/api/v1/webhooks/stats` | Aggregate metrics (`?from=&to=`, success rate, avg response time across attempted deliveries) |
| `GET` | `/umbraco/api/v1/webhooks/{id}/deliveries` | Delivery history (supports `?status=` or repeated `?statuses=`) |
| `GET` | `/umbraco/api/v1/webhooks/deliveries/{id}` | Full webhook delivery detail (redacted request headers, response headers/body, `dateSent`, `nextRetryUtc`, duration, attempt) |
| `POST` | `/umbraco/api/v1/webhooks/deliveries/{id}/retry` | Reset webhook delivery to `Pending` and immediately retry (`409 Conflict` if already `Sending`) |

## Related Topics

- [Notification System](../notifications/notification-system.md)
- [Email System](../email/email-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [UCP Protocol](../ucp/ucp-overview.md) *(uses a separate RFC 9421 ES256-signed webhook stream for agents)*
- [Internal Events, Jobs & Caching Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
