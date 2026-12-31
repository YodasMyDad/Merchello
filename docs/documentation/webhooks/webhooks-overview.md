---
description: Send signed HTTP webhooks for store events using Merchello's shared outbound delivery queue, signing, and retry pipeline.
---

# Outbound Webhooks

Merchello posts signed JSON (or form-encoded) HTTP webhooks to external endpoints whenever store events fire. Subscriptions are driven by the [notification pipeline](../notifications/notification-system.md) and share `OutboundDelivery` and [`OutboundDeliveryJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/OutboundDeliveryJob.cs) with the [email system](../email/email-overview.md).

!!! tip "Need multi-step branching, delays, or human approvals?"
    Outbound webhooks excel at signed HTTP push notifications. For visual multi-step commerce workflows (order review approvals, conditional branching, single-use coupon generation, scheduled digests, or Slack/CRM/ERP orchestration), install [`Umbraco.Community.Merchello.Automate`](../automation/index.md).

## Pipeline

```text
Notification -> WebhookNotificationHandler (priority 2200; 75 notifications)
  -> IWebhookService.QueueDeliveryAsync -> persist all OutboundDelivery rows (Pending)
  -> immediate DeliverAsync, at most 5s per request (atomic Pending/Retrying -> Sending)
  -> WebhookDispatcher.SendAsync -> persist Succeeded / Retrying / Failed / Abandoned
  -> Circuit breaker auto-disables dead endpoints after N consecutive failures (default 10)
  -> OutboundDeliveryJob retries due rows & recovers stale Sending rows
```

- [`WebhookNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Handlers/WebhookNotificationHandler.cs) handles **76** notifications across **16** categories, catching and logging all errors without rethrowing so webhook failures never break the triggering operation. When deliveries are queued, it sets `notification.State["WebhooksQueued"]` and `notification.State["LastWebhookDeliveryId"]` (used by `AbandonedCheckoutService` to track webhook-driven recovery outreach).
- **Rich Payloads:** Core `order.*`, `invoice.*`, `product.*`, and `customer.*` payloads include full entity context (line items, billing/shipping addresses, financial totals, variants, options, tags, and customer profile metadata) in strictly additive fields so existing subscribers remain backward-compatible.
- **Invoices with and without tax in the prices:** `amount` on a line is the price as it was entered. When one invoice holds both kinds of price, each line of the `order.created`, `order.updated` and `invoice.created` payloads has three more fields: `pricesIncludeTax` (whether `amount` includes tax), `displayAmount` and `displayLineTotal` (the unit price and line total as the shopper saw them: with tax, or without tax for a tax-exempt buyer). Discount lines have the last two. `displayLineTotal` adds up over all lines of the invoice, less its discounts on goods, to what was charged for the goods. An order payload holds only the lines of its own order, and discounts on delivery or on a payment fee are not discounts on goods. Invoices with one kind of price do not have these fields.
- Subscriptions match by `Topic` and `IsActive = true`, then by the optional `FilterExpression`, which is evaluated against every outgoing payload before a delivery row is created. A filter is up to 10 comparisons joined with `&&`, each `path operator literal` with `==`, `!=`, `>`, `>=`, `<` or `<=` and a quoted string, number, `true`/`false` or `null` literal. Paths are case-insensitive and resolve against the envelope (`topic`, `data.total`, `$.data.currencyCode`) and otherwise against `data` (for example `currencyCode == 'GBP' && total >= 100`). Filters are validated when a subscription is created or updated. A payload that does not match is skipped without a delivery row. A stored filter that cannot be parsed (for example free text saved before filters were evaluated) is never skipped silently: each event records an `Abandoned` delivery carrying the parse error and increments the subscription's failure count, and the Upgrade Assistant's outbound-webhooks check lists the subscription. Fix or clear the filter to resume deliveries.
- `QueueDeliveryAsync` persists rows for every matching active subscription before it sends anything. One request waits at most 5 seconds for all its emails and webhooks together. A receiver that needs longer still gets its full `TimeoutSeconds` and gets the event once: the request goes on without waiting for the answer. Webhooks that were not started are sent by `OutboundDeliveryJob`.

## Event Topics (73 Registered Across 16 Categories)

Registered in [`WebhookTopicRegistry`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/WebhookTopicRegistry.cs) (each with a `samplePayload`) with constants in [`Constants.WebhookTopics`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs) (`test.ping` is internal-only for subscription test deliveries):

| Category | Topics |
| --- | --- |
| **Orders** | `order.created`, `order.updated`, `order.status_changed`, `order.custom_status_changed`, `order.cancelled` *(from `InvoiceCancelledNotification`)*, `draft_order.created`, `draft_order.link_sent`, `draft_order.converted`, `draft_order.expired` |
| **Invoices** | `invoice.created` *(from `InvoiceSavedNotification`)*, `invoice.paid` *(from `PaymentCreatedNotification` and `PaymentCapturedNotification` when invoice status is `Paid`, and from `InvoicePaidByEditNotification` when an edit makes it paid)*, `invoice.refunded` *(from `PaymentRefundedNotification`)*, `invoice.deleted` |
| **Payments** | `payment.authorized`, `payment.captured`, `payment.failed`, `payment.dispute.opened`, `payment.dispute.resolved` |
| **Returns** | `return.requested`, `return.approved`, `return.rejected`, `return.received`, `return.refunded`, `return.status_changed` |
| **Products** | `product.created`, `product.updated`, `product.deleted` |
| **Reviews** | `review.created`, `review.approved`, `review.status_changed`, `review.replied`, `review.deleted` |
| **Inventory** | `inventory.adjusted`, `inventory.low_stock`, `inventory.reserved`, `inventory.allocated` |
| **Customers** | `customer.created`, `customer.updated` *(from `CustomerSavedNotification`)*, `customer.deleted`, `customer.merged` *(from `CustomersMergedNotification`)*, `customer.erased` *(zero-PII GDPR erasure from `CustomerErasedNotification`)* |
| **Shipments** | `shipment.created`, `shipment.updated`, `shipment.status_changed` *(from `ShipmentStatusChangedNotification`)* |
| **Discounts** | `discount.created`, `discount.updated`, `discount.deleted` |
| **Checkout** | `checkout.abandoned`, `checkout.abandoned.first`, `checkout.abandoned.reminder`, `checkout.abandoned.final`, `checkout.recovered`, `checkout.converted` |
| **Baskets** | `basket.created`, `basket.updated` *(item add/remove/quantity-change & clear)* |
| **Digital Products** | `digital.delivered` |
| **Fulfilment** | `fulfilment.submitted`, `fulfilment.failed`, `fulfilment.inventory_updated`, `fulfilment.product_synced` |
| **Gift Cards** | `gift_card.created`, `gift_card.activated`, `gift_card.redeemed`, `gift_card.reloaded`, `gift_card.expired` |
| **Subscriptions** | `subscription.created`, `subscription.renewed`, `subscription.payment_failed`, `subscription.trial_ending`, `subscription.cancelled`, `subscription.paused`, `subscription.resumed`, `subscription.ended` |

### `order.status_changed` reasons

`order.status_changed` is sent once for every real change of status. When the change follows from something else, `reason` says what:

| `reason` | Cause |
| --- | --- |
| `Shipments changed` | A shipment was created, updated, cancelled, or deleted |
| `Sent to the fulfilment provider` | The order was submitted |
| `The fulfilment provider did not accept the order` | The submission failed for good |
| `Expired unpaid checkout invoice` | An unpaid checkout expired |
| `Replaced by a newer checkout attempt` | The shopper changed the checkout and tried again |
| `Updated from the source store` | A new import changed an imported order |

Expired and replaced checkouts were never paid, so your endpoint may not have received `order.created` for them. Ignore orders it does not know.

## Creating a Subscription

Create subscriptions in **Merchello → Configuration → Developer → Webhooks** or via Admin API:

```http
POST /umbraco/api/v1/webhooks
Content-Type: application/json

{
  "name": "Order Created -> ERP",
  "topic": "order.created",
  "targetUrl": "https://my-erp.example.com/webhooks/merchello",
  "authType": 1,
  "timeoutSeconds": 30,
  "headers": { "X-Source": "merchello" }
}
```

- `TimeoutSeconds` is clamped to `1–300` seconds (defaults to `DefaultTimeoutSeconds`).
- Custom `headers` are validated against HTTP header token rules, CRLF control characters, and reserved headers (`Host`, `Content-Length`, `Transfer-Encoding`, `Content-Type`, `X-Merchello-*`).
- Saved header values are never shown: a `GET` returns `********` for each. Send `********` back under the same name to keep the value. Under a new name it is refused, so enter the value again when you rename a header.
- `201 Created` (and the backoffice creation dialog) returns the generated HMAC `secret` **once**; subsequent `GET`/`PUT` responses return `null`. Rotate anytime via `POST /umbraco/api/v1/webhooks/{id}/regenerate-secret`.

## Payload Envelope, Headers & HMAC Verification

JSON payloads use an envelope (`camelCase` except `api_version`):

```json
{ "id": "0194f2b0-0000-7000-8000-000000000001", "topic": "order.created", "timestamp": "2026-01-15T12:00:00Z", "api_version": "2024-01", "data": { } }
```

All dates in `data` are in UTC and end in `Z`.

Every delivery sends `X-Merchello-Topic` (topic key or `test.ping`), `X-Merchello-Delivery-Id` (`OutboundDelivery.Id` GUID for idempotency), `X-Merchello-Timestamp` (UTC Unix seconds), and `User-Agent: Merchello-Webhooks/1.0`. Sent request headers (`Authorization`, API key, and custom header values redacted as `[REDACTED]`) and full response headers persist on each delivery for inspection in **Delivery Details**.

| `WebhookAuthType` | Value | Behavior |
| --- | ---: | --- |
| `None` | `0` | No auth header |
| `HmacSha256` *(default)* | `1` | Base64 HMAC-SHA256 in `X-Merchello-Hmac-SHA256` |
| `HmacSha512` | `2` | Base64 HMAC-SHA512 in `X-Merchello-Hmac-SHA512` |
| `BearerToken` | `3` | `Authorization: Bearer {authHeaderValue}` |
| `ApiKey` | `4` | Custom header (`authHeaderName`, default `X-Api-Key`) |
| `BasicAuth` | `5` | `Authorization: Basic {base64(authHeaderValue)}` |

Signatures are computed over the exact UTF-8 bytes of the raw body using the 32-byte Base64 secret ([`WebhookDispatcher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Services/WebhookDispatcher.cs)). Missing or undecryptable secrets fail closed without sending an unsigned request. Verify with constant-time comparison:

```csharp
using System.Security.Cryptography;
using System.Text;

public static bool VerifyWebhook(byte[] rawBody, string? signature, string secret)
{
    if (string.IsNullOrEmpty(signature)) return false;
    var expected = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), rawBody));
    var sigBytes = Encoding.UTF8.GetBytes(signature);
    var expectedBytes = Encoding.UTF8.GetBytes(expected);
    return sigBytes.Length == expectedBytes.Length && CryptographicOperations.FixedTimeEquals(sigBytes, expectedBytes);
}
```

!!! note "Encryption at rest"
    `Secret`, `AuthHeaderValue`, and custom `Headers` values are encrypted at rest via `IProviderSettingsProtector` (`dp::v1::`, ASP.NET Core Data Protection) with transparent plaintext read fallback for pre-existing rows. Persist Data Protection keys across restarts and multi-node deployments.

## Delivery, Retries, Security & Configuration

- **Statuses:** `Pending` (queued), `Sending` (atomically claimed), `Succeeded` (HTTP 2xx), `Failed` (terminal failure on `test.ping`), `Retrying` (awaiting `NextRetryUtc`), `Abandoned` (retries exhausted, payload > `MaxPayloadSizeBytes`, or subscription deleted).
- **Retry schedule:** Retries while `AttemptNumber < MaxRetries` (total attempts, default `5` = 1 initial + 4 retries) via `RetryDelaysSeconds` (defaults `[60, 300, 900, 3600, 14400]`), then transitions to `Abandoned`. On `429` / `503` with `Retry-After`, Merchello honors the longer delay (up to 4h). `test.ping` deliveries never auto-retry. Manual retries use the subscription's latest URL, auth, and headers, and also wait at most 5 seconds; the delivery shows `Sending` until the receiver answers.
- **Links in payloads:** Links that give access (cart recovery, download and payment links) are encrypted in the stored payload and shown as `[hidden]` in the delivery log. The receiver gets the real link, also on a retry.
- **Stale recovery & cleanup:** `OutboundDeliveryJob` processes up to 100 due webhook rows per cycle, for at most 60 seconds (isolated from email retries), requeues `Sending` rows older than `360s` (`300s` max timeout + `60s` grace), and purges non-active rows (`Succeeded`/`Failed`/`Abandoned`) older than `DeliveryLogRetentionDays` hourly. Response bodies cap at 10,000 bytes/characters.
- **SSRF & timeouts:** [`UrlSecurityValidator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shared/Security/UrlSecurityValidator.cs) runs on create, update, ping, and every delivery; the named `Webhooks` `HttpClient` uses `CreateSafeSocketsHttpHandler()` (`AllowAutoRedirect = false` + connect-time IP validation) so `3xx` redirects are never followed. `HttpClient` uses `Timeout.InfiniteTimeSpan` with per-subscription `TimeoutSeconds` (`1–300`) enforced via a linked `CancellationTokenSource` (URL ping uses fixed `10s`).
- **Auto-disable circuit breaker:** Each subscription tracks `consecutiveFailures`, `autoDisabledAtUtc`, and `autoDisabledReason`. When non-test deliveries fail `CircuitBreakerFailureThreshold` times in a row (default `10`; set `<= 0` to disable), Merchello automatically deactivates the subscription, abandons queued retries for that dead endpoint, logs a `WebhookSubscription` `Deactivated` entry to the [Compliance Audit Trail](../store-configuration/audit-trail.md), and surfaces an **Auto-Disabled** badge, warning banner, and 1-click **Re-enable** action in Backoffice. Any successful delivery or manual re-enable (`PUT /umbraco/api/v1/webhooks/{id}` with `isActive: true`) resets `consecutiveFailures` to `0` and clears the auto-disable metadata.
- **Configuration (`Merchello:Webhooks` → `WebhookSettings`):** `MaxRetries` (`5`), `RetryDelaysSeconds` (`[60, 300, 900, 3600, 14400]`; configuring replaces defaults), `DeliveryIntervalSeconds` (`10`), `DefaultTimeoutSeconds` (`30`), `MaxPayloadSizeBytes` (`1000000`), `DeliveryLogRetentionDays` (`30`), `CircuitBreakerFailureThreshold` (`10`). See [Configuration Reference](../getting-started/configuration-reference.md).

## Backoffice API

Requires `MerchelloAuthorizationPolicies.SectionAccessMerchello` plus `Merchello.Settings.Read` (reads) or `Merchello.Settings.Write` (mutations/test/retry). The request and response bodies of a delivery also need `Merchello.Customers.Read`, because an order names its customer ([details](../store-configuration/permissions-and-rbac.md#customer-data-on-other-pages)). Source: [WebhooksApiController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/WebhooksApiController.cs).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` / `POST` | `/umbraco/api/v1/webhooks` | List subscriptions (`topic`, `isActive`, `searchTerm`) / create (returns `secret` once on `201`) |
| `GET` / `PUT` / `DELETE` | `/umbraco/api/v1/webhooks/{id}` | Detail (`hasAuthHeaderValue`, `headers`, 10 recent deliveries) / update / delete (abandons queued) |
| `POST` | `/umbraco/api/v1/webhooks/{id}/test`, `/regenerate-secret` | Send `test.ping` (no auto-retry) / rotate HMAC secret |
| `GET` | `/umbraco/api/v1/webhooks/topics`, `/topics/by-category` | List all 73 registered topics with `samplePayload` / grouped by category |
| `POST` | `/umbraco/api/v1/webhooks/ping` | Connectivity test (`{ "url": "https://..." }`, `X-Merchello-Topic: ping`) |
| `GET` | `/umbraco/api/v1/webhooks/stats` | Aggregate metrics (`?from=&to=`, success rate, avg response time) |
| `GET` | `/umbraco/api/v1/webhooks/{id}/deliveries`, `/deliveries/{id}` | Delivery history (`?status=` / `?statuses=`) and full detail (redacted headers, response, `dateSent`, `nextRetryUtc`, duration, attempt) |
| `POST` | `/umbraco/api/v1/webhooks/deliveries/{id}/retry` | Reset to `Pending` and retry immediately (`409 Conflict` if already `Sending`) |

## Related Topics

- [Notification System](../notifications/notification-system.md)
- [Email System](../email/email-overview.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [UCP Protocol](../ucp/ucp-overview.md) *(uses a separate RFC 9421 ES256-signed webhook stream for agents)*
- [Internal Events, Jobs & Caching Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
