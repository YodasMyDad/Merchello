---
description: How Merchello protects downloads, UCP, MCP OAuth, checkout sign-in, discount codes, gift cards, webhooks, and upsell tracking with ASP.NET Core Rate Limiter policies and IRateLimiter.
---

# Rate Limiting

Merchello layers two rate-limiting mechanisms to protect storefront, checkout, webhook, MCP, and protocol endpoints:

1. **ASP.NET Core Rate Limiter policies (`"downloads"`, `"ucp"`, `"mcp-oauth"`, `"mcp"`):** fixed-window HTTP middleware policies registered in [`MerchelloBuilderExtensions.Host.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Host.cs) (`app.UseRateLimiter()` runs at the start of `UmbracoPipelineFilter.PostPipeline`, after `UseRouting` and `UseAuthentication` so `[EnableRateLimiting]` metadata and `HttpContext.User` are visible, and before `MerchelloStoreContextMiddleware`; `RejectionStatusCode = 429`).
2. **`IRateLimiter` (`AtomicRateLimiter`):** singleton in-memory per-key limiter registered in [`MerchelloBuilderExtensions.Services.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Services.cs) across **65** guarded rate-limit checks (**75** `TryAcquire` call sites across **38** controllers, middleware components, and services).

## ASP.NET Core Rate Limiter Policies

| Policy | Applied To | Partition Key | Permit Limit | Window | Queue (`OldestFirst`) |
| --- | --- | --- | ---: | --- | ---: |
| `"downloads"` | `DownloadsController` (`GET /api/merchello/downloads/{token}`), `StorefrontApiController` (`POST /custom-uploads`) | `user:{name}` or `ip:{ip}` | `30` | `1 min` | `5` |
| `"ucp"` | All **4** UCP controllers (`UcpCartController`, `UcpCatalogController`, `UcpCheckoutSessionsController`, `UcpOrdersController`) + `WellKnownController` (**5** controllers total) | `ucp-ip:{ip}` | `120` | `1 min` | `10` |
| `"mcp-oauth"` | `McpOAuthController` (`/merchello/oauth/*`), `McpWellKnownController` | `mcp-oauth-ip:{ip}` | `60` | `1 min` | `5` |
| `"mcp"` | `McpEndpointController` (`/merchello/mcp`) | `mcp-ip:{ip}` | `300` | `1 min` | `10` |

## Reverse Proxy Configuration (`Merchello:ReverseProxy`)

Behind Nginx, Cloudflare, Azure Front Door, or container ingress, `HttpContext.Connection.RemoteIpAddress` reflects the proxy's IP unless forwarded headers are configured—which would cause all shoppers to share a single IP bucket. Opt in to ASP.NET Core `UseForwardedHeaders()` in `PreRouting` via `Merchello:ReverseProxy` (`ReverseProxySettings`):

```json
{
  "Merchello": {
    "ReverseProxy": {
      "Enabled": true,
      "ForwardLimit": 1,
      "KnownProxies": ["10.0.0.5"],
      "KnownNetworks": ["10.0.0.0/8"],
      "ClearDefaultKnownProxies": false,
      "ForwardHost": false
    }
  }
}
```

- `Enabled` defaults to `false` so untrusted `X-Forwarded-For` headers are never trusted by default.
- Always enumerate explicit `KnownProxies` / `KnownNetworks` before setting `ClearDefaultKnownProxies: true` (which clears ASP.NET Core's default loopback-only proxy allowlist).
- Set `ForwardHost: true` only when the proxy also rewrites `X-Forwarded-Host` for multi-store domain resolution.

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

### Built-In `IRateLimiter` Call Sites (65 Checks / 75 Calls Across 38 Classes)

| Flow | Component(s) | Key Pattern(s) | Limit |
| --- | --- | --- | --- |
| M2M Admin API keys | `CommerceApiKeyMiddleware`, `CommerceApiKeyAuthenticationHandler` | `commerce-api-key:{keyId}`, `commerce-api-key-auth-fail:{ip}` | Per-key `RateLimitPerMinute` (`1–10,000`, default `120`) + `30` invalid attempts / 1 min / IP (`429` + `Retry-After`) |
| Checkout flow & payments | `CheckoutApiController`, `CheckoutPaymentsApiController`, `CheckoutPaymentSessionApiController`, `PaymentService` | `checkout-flow:{bucket}:{ip}`, `checkout-pay:{bucket}:{ip}`, `payment_rate_{invoiceId}`, `payment_process_{invoiceId}` | `60/min/IP` flow buckets; `30/min/IP` payment buckets; `10/min/invoice` session creation |
| Discounts, promo codes & links | `CheckoutApiController`, `CheckoutDiscountService`, `DiscountLinkController`, `DiscountLinkMiddleware`, `GoogleAutoDiscountMiddleware` | `discount-code-ip:{ip}`, `discount-code-attempts:{basketId}`, `discount-link:{ip}` | `15/min/IP` + `5/min/basket` code attempts; `30/min/IP` shareable discount links (`429`) |
| Gift cards & store credit | `CheckoutGiftCardsApiController`, `CheckoutApiController` | `giftcard:{ip}` *(plus `GiftCardPinFailureTracker`: 5 failed PIN attempts / card / 15 min)* | `10/min/IP` shared bucket (`429`) |
| Guest order lookup & status | `CheckoutApiController`, `OrderStatusController` | `order-status:{ip}`, `order-lookup-ip:{ip}`, `order-lookup:{ip}:{order}` | `60/min/IP` status; `15/15min/IP` & `5/15min/IP+order` lookup (`429`) |
| Checkout auth, recovery & capture | `CheckoutApiController`, `MerchelloCheckoutController`, `CheckoutPasswordResetController`, `CheckoutRecoveryUnsubscribeController` | `checkout-sign-in-ip:{ip}`, `checkout-sign-in:{ip}:{email}`, `forgot-password:{ip}`, `checkout-reset-*:{ip}`, `checkout-capture:{ip}`, `cart-recovery:{ip}`, `cart-unsubscribe:{ip}` | Sign-in `30/5m/IP` & `10/5m/IP+email`; forgot-password `5/15m/IP` (`200`); reset and recovery API `10/min/IP`; recovery page `20/min/IP`; capture `30/min/IP` |
| Address lookup & draft links | `CheckoutApiController`, `DraftOrderCheckoutController` | `address-lookup:{suggestions,resolve}:{ip}`, `draft-link:{bucket}:{ip}` | `30/min` suggestions, `20/min` resolve, `20/min` draft links (`429`) |
| Post-purchase upsells & client logs | `PostPurchaseUpsellController`, `CheckoutLogApiController` | `post-purchase-ip:{action}:{ip}`, `post-purchase:{action}:{ip}:{invoiceId}`, `checkout-log:{ip}` | Dual IP/invoice limits (`get` 60/30, `preview` 60/20, `add`/`skip` 30/10 per min); logs `20/min/IP` (`204` silent) |
| Storefront basket, regions & uploads | `StorefrontApiController` | `storefront-basket-create-ip:{ip}`, `storefront-regions-ip:{ip}`, `custom-upload:{min,hr}:{ip}` | `60/min/IP` new baskets; `120/min/IP` regions; `10/min` & `50/hr/IP` custom uploads (`429`) |
| Headless Catalog & Search API | `StorefrontCatalogApiController` | `storefront-catalog:{ip}` *(shared across all 9 catalog/search endpoints)* | `120/min/IP` (`429` + `Retry-After`) |
| Product feeds & sitemaps | `ProductFeedsPublicController`, `ProductSitemapController` | `product-feeds-public:{ip}`, `product-sitemap:{ip}` | Fixed-window per-IP throttling (`429`) |
| Product reviews & invitations | `StorefrontReviewsApiController`, `ReviewSubmissionController` | `review-submit:{min,hr}:{ip}`, `review-photo:{min,hr}:{ip}`, `review-vote:min:{ip}` | Submit `3/min` & `12/hr`; photos `12/min` & `60/hr`; votes `60/min` (`429`) |
| Back-in-Stock Waitlist | `StorefrontBackInStockApiController`, `BackInStockUnsubscribeController` | `waitlist-sub-{min,hr}:{ip}`, `waitlist-unsub:{ip}`, `waitlist-unsub-get:{ip}` | Subscribe `10/min` & `40/hr`; unsubscribe `20/min` POST / `30/min` GET (`429`) |
| Account portal, vault & lifecycle | `CustomerAccountApiController`, `StorefrontSavedPaymentMethodsController`, `CustomerAccountActivationController`, `CustomerMarketingConsentController` | `account-mutation-ip:{ip}`, `account:{action}:{customerId}`, `vault:{bucket}:{cust,ip}:*`, `marketing-confirm:{ip}` | Account `60/min/IP` + per-action limits; vault `15/min/customer` & `30/min/IP`; activation `20/min` GET & `10/min` POST |
| Upsell analytics batching | `StorefrontUpsellController` | `upsell-events:{ip}` | `60/min/IP` (`429`) |
| Inbound webhooks | `WebhookSecurityService`, `FulfilmentWebhookController` | `webhook_rate_{provider}_{ip}`, `fulfilment_webhook_rate_{provider}_{ip}` | `60/min` payment & `120/min` fulfilment per provider/IP (`429`) |
| UCP checkout links | `UcpCheckoutLinkController` | `ucp-checkout-link:{ip}` | `20/min/IP` (`429`) |
| UCP & Built-in MCP server | `UCPProtocolAdapter`, `McpOAuthService`, `McpRequestAuthenticator`, `McpJsonRpcDispatcher` | Agent rate bucket, DCR IP, per-credential RPM, daily quota | `20` DCR/hr/IP, configurable per-credential RPM (`60`) & daily tool quota (`2000`) |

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
