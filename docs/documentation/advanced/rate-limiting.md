---
description: How Merchello protects downloads, UCP, MCP OAuth, checkout sign-in, discount codes, gift cards, webhooks, and upsell tracking with ASP.NET Core Rate Limiter policies and IRateLimiter.
---

# Rate Limiting

Merchello layers two rate-limiting mechanisms to protect storefront, checkout, webhook, MCP, and protocol endpoints:

1. **ASP.NET Core Rate Limiter policies (`"downloads"`, `"ucp"`, `"mcp-oauth"`):** fixed-window HTTP middleware policies registered in [`MerchelloBuilderExtensions.Host.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Host.cs) (`UmbracoPipelineFilter.PostRouting`, `RejectionStatusCode = 429`).
2. **`IRateLimiter` (`AtomicRateLimiter`):** singleton in-memory per-key limiter registered in [`MerchelloBuilderExtensions.Services.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Services.cs) across 27+ service and controller call sites.

## ASP.NET Core Rate Limiter Policies

| Policy | Applied To | Partition Key | Permit Limit | Window | Queue (`OldestFirst`) |
| --- | --- | --- | ---: | --- | ---: |
| `"downloads"` | `DownloadsController` (`GET /api/merchello/downloads/{token}`), `StorefrontApiController` custom uploads | `user:{name}` or `ip:{ip}` | `30` | `1 min` | `5` |
| `"ucp"` | All 5 UCP controllers (`/api/v1/*`) + `WellKnownController` | `ucp-ip:{ip}` | `120` | `1 min` | `10` |
| `"mcp-oauth"` | `McpOAuthController` (`/merchello/oauth/*`), `McpWellKnownController` | `mcp-oauth-ip:{ip}` | `60` | `1 min` | `5` |

## Application Rate Limiter (`IRateLimiter`)

```csharp
public interface IRateLimiter
{
    RateLimitResult TryAcquire(string key, int maxAttempts, TimeSpan window);
    int GetCurrentCount(string key);
    void Reset(string key);
}
```

`RateLimitResult` exposes `IsAllowed`, `CurrentCount`, `MaxAttempts`, and `RetryAfter` (`TimeSpan?`, set only when denied).

- **`AtomicRateLimiter`:** manages a bounded `ConcurrentDictionary<string, RateLimitBucket>` (`MaxBuckets = 50_000`) with per-bucket locks (fixed window per key, zero global contention) and a 5-minute cleanup timer.
- **In-memory scope:** buckets live per host instance in multi-node deployments (see [Rate Limiting v2 roadmap](../planned/planned-features.md)).

### Built-In `IRateLimiter` Call Sites

| Flow | Component | Key Pattern | Limit |
| --- | --- | --- | --- |
| Discount code validation | `CheckoutDiscountService` | `discount-code-attempts:{basketId}` | 5 / 1 min (`429`) |
| Payment session creation | `PaymentService` | `payment_rate_{invoiceId}` | 10 / 1 min |
| Payment / Fulfilment webhooks | `WebhookSecurityService` / `FulfilmentWebhookController` | `webhook_rate_{provider}_{ip}` / fulfilment IP | 60 / 1 min / 120 / 1 min (`429`) |
| Address lookup suggestions / resolve | `CheckoutApiController` | `address-lookup:{suggestions,resolve}:{ip}` | 30 / 1 min & 20 / 1 min (`429`) |
| Checkout sign-in (IP / IP+email) | `CheckoutApiController` | `checkout-sign-in-ip:{ip}`, `checkout-sign-in:{ip}:{email}` | 30 / 5 min & 10 / 5 min (`429`) |
| Password reset request / validate / submit | `CheckoutApiController` | `forgot-password:{ip}`, `checkout-reset-{validate,password}:{ip}` | 5 / 15 min *(returns `200`)*; 10 / 1 min (`429`) |
| Cart recovery, gift cards, draft links, custom uploads | `CheckoutApiController`, `CheckoutGiftCardsApiController`, `DraftOrderCheckoutController`, `StorefrontApiController` | Per-IP / per-session keys (plus `GiftCardPinFailureTracker` locking out after 5 failed PIN attempts per card / 15 min) | Fixed-window `429` throttling |
| Headless Catalog &amp; Search API | `StorefrontCatalogApiController` | Per-IP catalog search / suggest keys | 120 / 1 min (`429`) |
| Client checkout logging | `CheckoutLogApiController` | `checkout-log:{ip}` | 20 / 1 min *(silently returns `204`)* |
| Upsell analytics batching | `StorefrontUpsellController` | `upsell-events:{ip}` | 60 / 1 min (`429`) |
| Built-in MCP server | `McpOAuthController`, `McpEndpointController` | DCR IP, per-credential RPM, daily quota | 20 DCR/hr, configurable RPM (`60`) & daily quota (`2000`) |

## Custom Usage Example

```csharp
var key = $"verify-code:{sessionId}";
var limit = rateLimiter.TryAcquire(key, maxAttempts: 5, window: TimeSpan.FromMinutes(15));
if (!limit.IsAllowed)
{
    Response.Headers.RetryAfter = Math.Ceiling(limit.RetryAfter?.TotalSeconds ?? 60).ToString("F0");
    return StatusCode(StatusCodes.Status429TooManyRequests, new { retryAfterSeconds = limit.RetryAfter?.TotalSeconds });
}
if (IsValid(code)) rateLimiter.Reset(key);
```

**Key files:** `src/Merchello.Core/Shared/RateLimiting/{Interfaces/IRateLimiter,AtomicRateLimiter,RateLimitBucket,Models/RateLimitResult}.cs`, `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.{Host,Services}.cs`.

## Related Guides

- [Checkout API Reference](../api/checkout-api.md) | [Storefront API Reference](../api/storefront-api.md) | [Webhook API](../api/webhook-api.md) | [UCP](../ucp/ucp-overview.md)
