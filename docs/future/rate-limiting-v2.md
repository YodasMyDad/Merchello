# Rate Limiting v2 Blueprint (`4.x`)

Centralized configuration-driven HTTP rate-limiting middleware, declarative action filters, RFC 6585 headers, telemetry, notifications, and distributed Redis backend.
See [rate-limiting.md](../documentation/advanced/rate-limiting.md) and [events-jobs-caching.md](../internal/events-jobs-caching.md#rate-limiting).

## 1. Current Baseline (Verified in `src/`)

- **Core primitive (`src/Merchello.Core/Shared/RateLimiting/`):** `IRateLimiter` / `AtomicRateLimiter` (Singleton, **bounded `MaxBuckets = 50_000`** with `EnforceCapacity` eviction, 5m cleanup timer, fixed-window `RateLimitBucket`, `RateLimitResult`).
- **3 ASP.NET Core partitioned policies (`MerchelloBuilderExtensions.Host.cs`, mounted via `UmbracoPipelineFilter.PostRouting`, `RejectionStatusCode = 429`):**
  - `"downloads"`: 30/min per `user:{name}`/`ip:{ip}`, queue 5 (`DownloadsController`, `StorefrontApiController` custom uploads).
  - `"ucp"`: 120/min per `ucp-ip:{ip}`, queue 10 (all 5 UCP + `WellKnown` controllers).
  - `"mcp-oauth"`: 60/min per `mcp-oauth-ip:{ip}`, queue 5 (`McpOAuthController`, `McpWellKnownController`).
- **27+ hardcoded `IRateLimiter.TryAcquire` call sites across 13+ classes** (Checkout auth/recovery/lookup/discount/log/gift-cards/unsubscribe, Draft order checkout, Storefront custom uploads [min+hr] & upsells, Payment sessions & webhooks, Fulfilment webhooks, MCP DCR/RPM/daily quota).
- **Currently unprotected public surfaces to cover in v2:** `/api/merchello/storefront/catalog/*` (search/suggest — high DB/Lucene fan-out risk) and `/api/merchello/account/*` (customer account portal).
- **Unbuilt v2 scope:** `Merchello:RateLimiting` config (`RateLimitOptions`, `RateLimitPolicy`, `RateLimitKeyStrategy`), `RateLimitMiddleware`, `RateLimitAttribute`/`RateLimitActionFilter`, RFC 6585 headers & `429` envelope, `IRateLimitMetrics`/`RateLimitStats`, `RateLimitExceededNotification`/`RateLimitNearLimitNotification`, and `IDistributedRateLimiter`/`RedisRateLimiter`.

## 2. Configuration Model (`Merchello:RateLimiting`, No DB Tables)

| Type | Members & Defaults | Purpose |
| --- | --- | --- |
| `RateLimitOptions` | `Enabled = true`, `DefaultLimit = 100`, `DefaultWindowSeconds = 60`, `IncludeHeaders = true`, `WhitelistedIps = []` (IP/CIDR), `LimitExceededMessage`, `ClientIdHeader?`, `UseForwardedHeaders = true`, `Policies: Dictionary<string, RateLimitPolicy>` | Global settings & named policy dictionary |
| `RateLimitPolicy` | `Limit`, `WindowSeconds`, `KeyStrategy = Ip`, `BurstLimit = 0`, `StoreScoped = false`, `SilentStatusCode?` | Per-policy cap (`Limit + BurstLimit`), partitioning, optional silent status override |
| `RateLimitKeyStrategy` | `Ip`, `Session`, `Customer`, `ApiKey`, `IpAndEndpoint`, `Global` | Bucket key strategy (`Session` reads `Constants.Cookies.BasketId` `"MerchBasketId"` → IP fallback; `Customer` falls back to `Session` → IP) |

## 3. Global Middleware, Attribute Filter & RFC 6585 Contract

- **`RateLimitMiddleware` (`UseMerchelloRateLimiting()`, early in `MerchelloStartupFilter`):**
  - Pipeline: enabled? → Merchello path? → IP/CIDR whitelisted? → resolve policy → build key (including optional `StoreId` prefix under Multi-Store) → `TryAcquireAsync`/`TryAcquire` → `IRateLimitMetrics.RecordRequest` → emit `X-RateLimit-*` headers → allowed (>80% fires `RateLimitNearLimitNotification` + `LogInformation`) or denied (`LogWarning` + `RateLimitExceededNotification` + `429` JSON + `Retry-After`).
  - **Trusted proxy invariant:** Never blindly trust raw `X-Forwarded-For`; rely on ASP.NET Core `ForwardedHeadersMiddleware` with configured `KnownProxies`/`KnownNetworks`.
  - **Zero double-counting invariant:** Share IP resolution, CIDR whitelist, and bypass flags between middleware, `RateLimitActionFilter`, ASP.NET policies (`downloads`/`ucp`/`mcp-oauth`), and `McpRequestAuthenticator` (which already emits `X-RateLimit-*` headers driven by DB `MerchelloStore.Mcp.DefaultRateLimitPerMinute` & `DailyToolCallQuota`).
  - **Multi-window & silent-response preservation:** Preserve dual-window limits (`checkout-sign-in` IP+account, `custom-upload` 10/min + 50/hr) and silent denial codes (`POST /checkout/forgot-password` → `200 OK` anti-enumeration; `POST /checkout/log` → `204 NoContent`).
- **`RateLimitAttribute` & `RateLimitActionFilter` (`IAsyncActionFilter`):** Declarative `[RateLimit("policy")]` or inline `[RateLimit(limit, windowSeconds, KeyStrategy = ...)]` overrides on controllers/actions.
- **RFC 6585 Headers & `429` Envelope:** `X-RateLimit-Limit`, `X-RateLimit-Remaining`, `X-RateLimit-Reset` (Unix epoch), and `Retry-After` (seconds on `429` only). Body: `{ "error": "rate_limit_exceeded", "message": "...", "retryAfter": <seconds|null> }`.

## 4. Reconciled Policy & Caller Migration Matrix

| Policy | Routes / Existing Callers | Default Limit / Window | Strategy / Migration Notes |
| --- | --- | --- | --- |
| `"storefront"` | `/api/merchello/storefront/*` (incl. `StorefrontUpsellController`) | 100 / 60s | `Ip`; add write sub-policy (`30/60s` `Session`) for basket mutations |
| `"catalog-search"` | `/api/merchello/storefront/catalog/{search,search/suggest,*}` *(currently unprotected)* | 60 / 60s | `Ip` (protects DB/Lucene search from scraping/DoS) |
| `"account"` | `/api/merchello/account/*` *(currently unprotected)* | 60 / 60s | `Customer` → `Ip` |
| `"checkout"` | `/api/merchello/checkout/*` (addresses, shipping, capture, recover `10/60s`, unsubscribe, draft `/checkout/draft/*`) | 30 / 60s | `Session` (`MerchBasketId` → `Ip`); keep `10/60s` sub-policy for cart recovery & draft tokens |
| `"address-lookup"` | `/checkout/address-lookup/{suggestions,resolve}` | 30 / 60s & 20 / 60s | `Ip` (caps paid lookup API spend) |
| `"discount-code"` | `CheckoutDiscountService` (`/checkout/discount/apply`) & `CheckoutGiftCardsApiController` | 5 / 60s | Service key per `basketId` / `Ip` |
| `"payment"` | `/checkout/{pay,process-payment,express/*}` & `PaymentService` (`10/60s/invoice`) | 10 / 60s | `IpAndEndpoint` + per-invoice service key |
| `"auth"` | `/checkout/{sign-in,forgot-password,validate-reset-token,reset-password}` | 5 / 15m | `Ip` (+ account key on sign-in); **preserve silent `200 OK` on `forgot-password`** |
| `"checkout-log"` | `CheckoutLogApiController` (`/checkout/log`) | 20 / 60s | `Ip`; **preserve silent `204 NoContent`** |
| `"webhook"` | `WebhookSecurityService` (`60/60s` payments) & `FulfilmentWebhookController` (`120/60s`) | 60–120 / 60s | `Ip` + provider alias; review null-IP behavior behind reverse proxies |
| `"custom-upload"` | `StorefrontApiController` custom uploads (`10/60s` + `50/hr` + `"downloads"`) | 10 / 60s + 50 / 1h | Preserve dual minute + hour windows |
| `"downloads"` / `"ucp"` / `"mcp-oauth"` | Existing ASP.NET Core policies (`30/m`, `120/m`, `60/m`) + MCP DB quotas (`McpRequestAuthenticator`, `McpOAuthService` DCR `20/hr`, `McpJsonRpcDispatcher`) | Existing | Unify config visibility without double-counting or overriding DB-backed MCP quotas |

## 5. Metrics, Notifications & Distributed Redis Backend

- **Telemetry (`IRateLimitMetrics`):** `RecordRequest(endpoint, clientKey, allowed)`, `GetStatsAsync(from, to, ct)` → `RateLimitStats` (`TotalRequests`, `AllowedRequests`, `DeniedRequests`, `DenialRate`, `DenialsByEndpoint`, `TopOffenders`).
- **Notifications (`MerchelloNotification`, via `IMerchelloNotificationPublisher`):**
  - `RateLimitExceededNotification(clientKey, endpoint, currentCount, limit, clientIp, occurredAt)` (optional webhook `"ratelimit.exceeded"` via fault-tolerant handler).
  - `RateLimitNearLimitNotification(clientKey, endpoint, currentCount, limit, percentageUsed)` (default >80% threshold).
- **Distributed Backend (`IDistributedRateLimiter : IRateLimiter`, `RedisRateLimiter`):** `TryAcquireAsync(key, maxAttempts, window, ct)` using `IConnectionMultiplexer`, key `merchello:ratelimit:{key}`, and atomic Lua script (`INCR KEYS[1]`; if `1` then `EXPIRE KEYS[1] ARGV[1]`; return count). Async middleware/filters call `TryAcquireAsync` directly when available.

## 6. Layout & Phased Rollout

- **Core (`Merchello.Core/Shared/RateLimiting/`):** `Interfaces/{IRateLimitMetrics,IDistributedRateLimiter}.cs`, `Models/{RateLimitOptions,RateLimitPolicy,RateLimitKeyStrategy,RateLimitStats}.cs`, `Notifications/{RateLimitExceededNotification,RateLimitNearLimitNotification}.cs`, `RedisRateLimiter.cs`.
- **Web (`Merchello/`):** `Middleware/{RateLimitMiddleware,RateLimitMiddlewareExtensions}.cs`, `Filters/RateLimitActionFilter.cs`, `Attributes/RateLimitAttribute.cs`.
- **Phases:** (1) Options + `RateLimitMiddleware` + CIDR whitelist + trusted headers → (2) `RateLimitAttribute` / `RateLimitActionFilter` → (3) All `KeyStrategy` modes + Multi-Store keying → (4) RFC 6585 headers + `IRateLimitMetrics` + notifications → (5) Protect `/storefront/catalog/*` & `/account/*` and migrate hardcoded callers without double-counting → (6) `IDistributedRateLimiter` + `RedisRateLimiter`.
