# Rate Limiting v2 — Centralized Middleware, Policies & Monitoring

Architectural blueprint for consolidating Merchello's ad-hoc rate limiting into a configuration-driven, global middleware + attribute/filter system with RFC 6585 headers, metrics, notifications, and a future distributed (Redis) backend. See existing developer docs in [../documentation/advanced/rate-limiting.md](../documentation/advanced/rate-limiting.md) and notifications in [../documentation/notifications/notification-system.md](../documentation/notifications/notification-system.md).

## Status & Existing Scaffolding

**Status:** Partially implemented (core primitive + ad-hoc callers exist; centralized config, middleware, headers, filters, metrics, notifications, and Redis backend are unbuilt).

### Already Implemented in `src/`

- **Core primitive (`src/Merchello.Core/Shared/RateLimiting/`):**
  - `Interfaces/IRateLimiter.cs` — `TryAcquire(string key, int maxAttempts, TimeSpan window)`, `GetCurrentCount(string key)`, `Reset(string key)`.
  - `AtomicRateLimiter.cs` (`IRateLimiter, IDisposable`) — singleton registered in `Startup.cs` (`AddSingleton<IRateLimiter, AtomicRateLimiter>()`). Uses `ConcurrentDictionary<string, RateLimitBucket>` with a 5-minute background cleanup `Timer`. *Implementation note:* XML docs mention "sliding window", but `RateLimitBucket` implements a **fixed window** (resets `_count = 1` and `_expiry = now.Add(window)` when `now >= _expiry`) guarded by a per-bucket `lock`.
  - `RateLimitBucket.cs` (`internal sealed`) — per-key synchronized counter + expiry.
  - `Models/RateLimitResult.cs` — `IsAllowed`, `CurrentCount`, `MaxAttempts`, `RetryAfter` (`TimeSpan?`), plus `Allowed(...)` and `RateLimited(...)` factories.
  - Tests: `src/Merchello.Tests/RateLimiting/AtomicRateLimiterTests.cs` (plus mocked `IRateLimiter` in `ServiceTestFixture`, `PaymentServiceTests`, `WebhookSecurityServiceTests`, `PaymentStatusCalculationTests`).
- **ASP.NET Core built-in limiter (`downloads`):**
  - `src/Merchello/Startup.cs` registers `AddRateLimiter(...)` with a `"downloads"` `FixedWindowLimiter` (`PermitLimit = 30`, `Window = 1 min`, `QueueProcessingOrder = OldestFirst`, `QueueLimit = 5`). *Codebase note:* uses global `AddFixedWindowLimiter`, **not** a per-IP partitioned policy.
  - `src/Merchello/Composers/MerchelloStartupFilter.cs` invokes `app.UseRateLimiter()` automatically on host opt-in.
  - `src/Merchello/Controllers/DownloadsController.cs` applies `[EnableRateLimiting("downloads")]` to `GET /api/merchello/downloads/{token}`.
- **Active hardcoded `IRateLimiter` callers (9 `TryAcquire` call sites across 5 classes + `DownloadsController` = 10 protected sites):**

| Component | Endpoint / Operation | Key Pattern | Current Limit | Window | Denial Behavior |
| --- | --- | --- | --- | --- | --- |
| `WebhookSecurityService` | `POST /umbraco/merchello/webhooks/payments/{providerAlias}` | `webhook_rate_{providerAlias}_{ip}` | `MaxWebhooksPerMinute = 60` | 1 min | `429` (skips if IP null/empty) |
| `CheckoutDiscountService` | `POST /api/merchello/checkout/discount/apply` | `discount-code-attempts:{basketId}` | `MAX_DISCOUNT_CODE_ATTEMPTS_PER_MINUTE = 5` | 1 min | Error message w/ `RetryAfter` |
| `PaymentService` | `CreatePaymentSessionAsync` | `payment_rate_{invoiceId}` | `MaxPaymentSessionsPerMinute = 10` | 1 min | `PaymentSessionResult.Failed` |
| `CheckoutApiController` | `POST /api/merchello/checkout/address-lookup/suggestions` | `address-lookup:suggestions:{ip}` | `MaxAddressLookupSuggestionsPerMinute = 30` | 1 min | `429` |
| `CheckoutApiController` | `POST /api/merchello/checkout/address-lookup/resolve` | `address-lookup:resolve:{ip}` | `MaxAddressLookupResolvesPerMinute = 20` | 1 min | `429` |
| `CheckoutApiController` | `POST /api/merchello/checkout/forgot-password` | `forgot-password:{ip}` | `5` (literal) | 15 min | Silent `200 OK` (anti-enumeration) |
| `CheckoutApiController` | `GET /api/merchello/checkout/recover/{token}` | `cart-recovery:{ip}` | `MaxRecoveryAttemptsPerMinute = 10` | 1 min | `429` w/ `retryAfterSeconds` |
| `CheckoutApiController` | `GET /api/merchello/checkout/recover/{token}/validate` | `cart-recovery:{ip}` (shared) | `MaxRecoveryAttemptsPerMinute = 10` | 1 min | `429` w/ `retryAfterSeconds` |
| `CheckoutLogApiController` | `POST /api/merchello/checkout/log` | `checkout-log:{ip}` | `20` (literal) | 1 min | Silent `204 NoContent` |
| `DownloadsController` | `GET /api/merchello/downloads/{token}` | Global `"downloads"` policy | `PermitLimit = 30` (`QueueLimit = 5`) | 1 min | ASP.NET Core `503`/`429` |

*(Codebase notes: `CheckoutApiController` retains unused `MaxCheckEmailAttemptsPerMinute = 10` / `CheckEmailRateLimitWindow` constants since `POST /check-email` now always returns `false`; `FulfilmentWebhookController`, `StorefrontApiController`, `CheckoutPaymentsApiController` express/direct routes, and UCP `api/v1/*` routes currently have no rate limiting.)*

### Unbuilt (Planned Scope)

- `RateLimitOptions`, `RateLimitPolicy`, `RateLimitKeyStrategy` + `Merchello:RateLimiting` configuration binding.
- `RateLimitMiddleware` + `UseMerchelloRateLimiting()` extension + `MerchelloStartupFilter` wiring.
- `RateLimitAttribute` + `RateLimitActionFilter` for declarative controller/action overrides.
- Standard RFC 6585 response headers (`X-RateLimit-*`, `Retry-After`) and JSON `429` envelope.
- `IRateLimitMetrics` + `RateLimitStats` request/denial telemetry.
- `RateLimitExceededNotification`, `RateLimitNearLimitNotification`, and alert handler(s).
- `IDistributedRateLimiter` + `RedisRateLimiter` for multi-instance deployments.
- Migration of all hardcoded callers above to policy configuration.

---

## Design Principles & Request Flow

- **Non-blocking & lightweight:** minimal latency on allowed requests; single counter per bucket; automatic expired-bucket cleanup; singleton `IRateLimiter`.
- **Centralized & layered:** global middleware handles transport-level protection for Merchello routes; attributes/filters handle endpoint overrides; service-level `IRateLimiter` + `IOptions<RateLimitOptions>` remains supported for domain-scoped keys (`basketId`, `invoiceId`, `providerAlias`).
- **Pipeline:** `Request` → `RateLimitMiddleware` (enabled? Merchello path? IP whitelisted?) → resolve `RateLimitPolicy` → build key (`KeyStrategy`) → `IRateLimiter.TryAcquire(key, Limit + BurstLimit, Window)` → record metrics (`IRateLimitMetrics`) → emit `X-RateLimit-*` headers → if allowed (>80% triggers `RateLimitNearLimitNotification` + Info log) call `next`; if denied emit Warning log + `RateLimitExceededNotification` + `429` JSON + `Retry-After`.

---

## Configuration Model (`Merchello:RateLimiting`)

Bound via `builder.Services.Configure<RateLimitOptions>(builder.Config.GetSection("Merchello:RateLimiting"))`. No new database tables are required.

| Type | Member | Type / Default | Purpose |
| --- | --- | --- | --- |
| `RateLimitOptions` | `Enabled` | `bool` (`true`) | Global kill switch |
| | `DefaultLimit` / `DefaultWindowSeconds` | `int` (`100`) / `int` (`60`) | Fallback policy when no named policy matches |
| | `IncludeHeaders` | `bool` (`true`) | Attach `X-RateLimit-*` response headers |
| | `WhitelistedIps` | `List<string>` (`[]`) | Exempt exact IPs or CIDR ranges (e.g. `127.0.0.1`, `::1`, `10.0.0.0/8`) |
| | `LimitExceededMessage` | `string` (`"Rate limit exceeded. Please retry later."`) | `message` field in 429 JSON response |
| | `ClientIdHeader` | `string?` (`null`, e.g. `"X-Api-Key"`, `"X-Client-Id"`) | Header inspected for `ApiKey` key strategy |
| | `UseForwardedHeaders` | `bool` (`true`) | Read first IP from `X-Forwarded-For` behind proxies |
| | `Policies` | `Dictionary<string, RateLimitPolicy>` | Named policies (see defaults below) |
| `RateLimitPolicy` | `Limit` / `WindowSeconds` | `int` / `int` | Base cap and window duration in seconds |
| | `KeyStrategy` | `RateLimitKeyStrategy` (`Ip`) | Client bucket partitioning strategy |
| | `BurstLimit` | `int` (`0`) | Extra burst allowance (`TryAcquire` uses `Limit + BurstLimit`) |
| `RateLimitKeyStrategy` | `Ip`, `Session`, `Customer`, `ApiKey`, `IpAndEndpoint`, `Global` | `enum` | Key construction mode |

### Default Named Policies

| Policy Name | Default `Limit` | `WindowSeconds` | Target `KeyStrategy` | Notes |
| --- | --- | --- | --- | --- |
| `"storefront"` | `100` | `60` | `Ip` | Storefront read routes |
| `"checkout"` | `30` | `60` | `Session` | Checkout flow & cart recovery |
| `"payment"` | `10` | `60` | `IpAndEndpoint` | Payment initiation & processing |
| `"webhook"` | `60` | `60` | `IpAndEndpoint` | Inbound provider webhooks |
| `"discount"` | `20` | `60` | `Ip` | Reconcile w/ existing service limit (`5/min` per `basketId`) |
| `"auth"` | `5` | `60` | `Ip` | Reconcile w/ existing `forgot-password` (`5/15m` per IP) |

---

## Global Middleware & Attribute Filter

### `RateLimitMiddleware` (`Merchello/Middleware/RateLimitMiddleware.cs`)

- **Registration:** `UseMerchelloRateLimiting()` extension (`RateLimitMiddlewareExtensions`) invoked early in the pipeline (before routing; wire in `MerchelloStartupFilter` alongside `app.UseRateLimiter()`).
- **Dependencies:** `RequestDelegate`, `IRateLimiter`, `IOptions<RateLimitOptions>`, `ILogger<RateLimitMiddleware>`, `IMerchelloNotificationPublisher` (spec used `INotificationPublisher`; codebase uses `IMerchelloNotificationPublisher`), plus `IRateLimitMetrics`.
- **Path Scope (`IsMerchelloEndpoint`):** `/api/merchello/*` and `/umbraco/merchello/*` (case-insensitive). *Codebase alignment:* consider covering `/api/v1/carts`, `/api/v1/checkout-sessions`, `/api/v1/orders` (UCP) and `/checkout/reset-password` if public exposure warrants it.
- **Path-to-Policy Precedence (`GetPolicyForPath`, first match wins):**
  1. `contains("/webhook")` → `"webhook"`
  2. `contains("/checkout/pay")` or `contains("/process-payment")` → `"payment"`
  3. `contains("/discount")` → `"discount"`
  4. `contains("/checkout")` → `"checkout"`
  5. `contains("/storefront")` → `"storefront"`
  6. Fallback → `DefaultLimit` / `DefaultWindowSeconds`
- **Key Construction (`BuildRateLimitKey`):**
  - `Ip`: `rate:{clientIp}`
  - `Session`: `rate:session:{basketId}` → fallback `clientIp`. *Codebase alignment:* spec referenced cookie `"merchello_basket"`; actual cookie constant is `Constants.Cookies.BasketId` (`"MerchBasketId"`).
  - `Customer`: `rate:customer:{customerId}` (`customer_id` claim) → fallback `Session` → fallback `clientIp`.
  - `ApiKey`: `rate:apikey:{headerValue}` (`ClientIdHeader`) → fallback `clientIp`.
  - `IpAndEndpoint`: `rate:{clientIp}:{endpointKey}` where `endpointKey` is the 3rd path segment (e.g., `api/merchello/checkout` → `checkout`, fallback `"default"`).
  - `Global`: `rate:global:{endpointKey}`.
- **Whitelist Matching:** exact IP string match or IPv4/IPv6 CIDR bit-mask comparison (equal address byte lengths, compare full bytes + remaining bitmask; malformed entries safely return `false`).

### `RateLimitAttribute` & `RateLimitActionFilter`

- `[RateLimitAttribute]` (`AttributeTargets.Method | AttributeTargets.Class`): supports named policy `[RateLimit("discount")]` or inline `[RateLimit(limit, windowSeconds, KeyStrategy = ...)]`.
- `RateLimitActionFilter : IAsyncActionFilter` (registered scoped + global MVC filter via `options.Filters.AddService<RateLimitActionFilter>()`): inspects `EndpointMetadata.OfType<RateLimitAttribute>()`, resolves named policy or inline settings, keys on `rate:action:{action}` (`Global`) or `rate:{clientIp}:action:{action}`, sets `X-RateLimit-Limit` / `X-RateLimit-Remaining`, and short-circuits with `429` JSON + `Retry-After` on denial.
- *Implementation invariant:* share IP resolution, CIDR whitelist check, and precedence rules between middleware and action filter so attributed actions do not bypass `UseForwardedHeaders` / `WhitelistedIps` or double-count against middleware.

### Response Headers & 429 Contract (RFC 6585)

| Header | Emitted On | Value |
| --- | --- | --- |
| `X-RateLimit-Limit` | All rate-limited responses (when `IncludeHeaders = true`) | `policy.Limit` |
| `X-RateLimit-Remaining` | All rate-limited responses | `Math.Max(0, policy.Limit - result.CurrentCount)` |
| `X-RateLimit-Reset` | All rate-limited responses (middleware) | Unix epoch seconds (`UtcNow + WindowSeconds`) |
| `Retry-After` | `429 Too Many Requests` only | `result.RetryAfter.TotalSeconds` (`"F0"`) |

`429` JSON body (`application/json`): `{ "error": "rate_limit_exceeded", "message": "<LimitExceededMessage>", "retryAfter": <seconds|null> }`.

---

## Endpoint Protection Matrix

| Category | Route Pattern | Default Limit | Window | Key Strategy | Risk |
| --- | --- | --- | --- | --- | --- |
| Storefront Read | `/api/merchello/storefront/basket`, `/currency` | 100/min | 60s | `Ip` | Low |
| Storefront Write | `/api/merchello/storefront/basket/add`, `/basket/update` | 30/min | 60s | `Session` | Medium |
| Checkout | `/api/merchello/checkout/addresses`, `/shipping` | 30/min | 60s | `Session` | Medium |
| Discount | `/api/merchello/checkout/discount/apply` | 20/min *(service: 5/min/basket)* | 60s | `Ip` | High |
| Payment Init | `/api/merchello/checkout/pay`, `/process-payment` | 10/min *(service: 10/min/invoice)* | 60s | `IpAndEndpoint` | Critical |
| Payment Webhook | `/umbraco/merchello/webhooks/payments/*` | 60/min | 60s | `Ip` + Provider | High |
| Express Checkout | `/api/merchello/checkout/express/*` | 20/min | 60s | `Session` | High |
| Shipping Quotes | `/api/merchello/checkout/shipping-groups` | 50/min *(attr example: 100/min)* | 60s | `Global` | Medium |

*(Existing specialized routes — `address-lookup/*`, `forgot-password`, `recover/*`, `checkout/log`, `downloads/*` — remain covered via dedicated policies in the migration plan below.)*

---

## Services, Metrics, Notifications & Distributed Limiting

```csharp
// Existing (Merchello.Core/Shared/RateLimiting/Interfaces/IRateLimiter.cs)
public interface IRateLimiter { RateLimitResult TryAcquire(string key, int maxAttempts, TimeSpan window); int GetCurrentCount(string key); void Reset(string key); }

// New — Telemetry (Merchello.Core/Shared/RateLimiting/Interfaces/IRateLimitMetrics.cs)
public interface IRateLimitMetrics { void RecordRequest(string endpoint, string clientKey, bool allowed); Task<RateLimitStats> GetStatsAsync(DateTime from, DateTime to, CancellationToken ct); }
public class RateLimitStats { public int TotalRequests { get; set; } public int AllowedRequests { get; set; } public int DeniedRequests { get; set; } public decimal DenialRate => TotalRequests > 0 ? (decimal)DeniedRequests / TotalRequests : 0; public Dictionary<string, int> DenialsByEndpoint { get; set; } = []; public Dictionary<string, int> TopOffenders { get; set; } = []; }

// Future — Multi-instance Redis (Merchello.Core/Shared/RateLimiting/Interfaces/IDistributedRateLimiter.cs)
public interface IDistributedRateLimiter : IRateLimiter { Task<RateLimitResult> TryAcquireAsync(string key, int maxAttempts, TimeSpan window, CancellationToken ct = default); }
```

- **Distributed Redis backend (`RedisRateLimiter`, future):** uses `IConnectionMultiplexer`, key `merchello:ratelimit:{key}`, and an atomic Lua script (`INCR KEYS[1]`; if `1` then `EXPIRE KEYS[1] ARGV[1]`; return count). Sync `TryAcquire` delegates to `TryAcquireAsync`; async callers (middleware/filter) should prefer `TryAcquireAsync` when `rateLimiter is IDistributedRateLimiter` to avoid thread-pool starvation.
- **Notifications (After-only, inherit `MerchelloNotification`, publish via `IMerchelloNotificationPublisher`):**
  - `RateLimitExceededNotification(string clientKey, string endpoint, int currentCount, int limit, string clientIp)` + `DateTime OccurredAt` (UTC).
  - `RateLimitNearLimitNotification(string clientKey, string endpoint, int currentCount, int limit, decimal percentageUsed)` — fired on allowed requests exceeding `80%` of `policy.Limit` (configurable threshold).
  - Example consumer (`RateLimitAlertHandler : INotificationAsyncHandler<RateLimitExceededNotification>`): logs warning and optionally dispatches webhook (`"ratelimit.exceeded"` via `IWebhookService`); must catch/log errors and never rethrow.
- **Structured Logging:** `LogWarning` on limit exceeded (`ClientIp`, `Path`/`Action`, `Key`, `Count`, `Limit`); `LogInformation` on near-limit (`>80%`).

---

## Security & Edge-Case Constraints

- **DDoS & cost protection:** run middleware before DB queries and paid external APIs (shipping quotes, tax calculation, address lookup); apply `Global` key strategy to cap aggregate external API spend against distributed attacks.
- **Bypass & spoofing prevention:** only honor `X-Forwarded-For` when deployed behind trusted proxies (prefer ASP.NET Core `ForwardedHeadersMiddleware` + known proxies/networks rather than blindly trusting raw headers); `Session` and `Customer` strategies fall back to IP so clearing cookies/sessions cannot bypass limits.
- **Silent-response endpoints:** `POST /api/merchello/checkout/forgot-password` (returns `200 OK` on limit hit to prevent email enumeration) and `POST /api/merchello/checkout/log` (returns `204 NoContent` so client telemetry never fails visibly) must preserve their silent responses when middleware is enabled (via explicit policy mode or attribute bypass while keeping service/controller-level checks).
- **Zero-trust webhook IP handling:** `WebhookSecurityService.IsRateLimited` currently returns `false` when `remoteIpAddress` is null/empty; review fallback behavior behind reverse proxies.

---

## Migration Plan for Existing Callers

Keep `IRateLimiter.TryAcquire()` intact; replace hardcoded constants with `IOptions<RateLimitOptions>` policy lookups (with safe fallback defaults).

| Existing Caller | Hardcoded Limit / Window | Target Policy / Action |
| --- | --- | --- |
| `WebhookSecurityService` | `60` / 1 min | `"webhook"` (preserve `providerAlias` + IP key) |
| `CheckoutDiscountService` | `5` / 1 min (`basketId`) | `"discount"` (align default or keep dedicated `"discount-code"` policy at `5/min`) |
| `PaymentService` | `10` / 1 min (`invoiceId`) | `"payment"` (preserve per-invoice key) |
| `CheckoutApiController` (`forgot-password`) | `5` / 15 min (IP) | `"auth"` (align 15-min window + preserve silent `200 OK`) |
| `CheckoutApiController` (`recover/*`, `recover/*/validate`) | `10` / 1 min (IP) | `"checkout"` or dedicated `"cart-recovery"` policy |
| `CheckoutApiController` (`address-lookup/suggestions`, `resolve`) | `30` / 1 min & `20` / 1 min (IP) | Add `"address-lookup-suggestions"` / `"address-lookup-resolve"` policies |
| `CheckoutLogApiController` (`checkout/log`) | `20` / 1 min (IP) | Add `"checkout-log"` policy + preserve silent `204` |
| `DownloadsController` (`downloads/{token}`) | `30` / 1 min, `QueueLimit = 5` (built-in) | `"downloads"` — either migrate to `IRateLimiter` for consistency or partition built-in limiter per IP/customer |

---

## Planned File Layout, Testing & Phased Rollout

- **New files in `src/Merchello.Core/Shared/RateLimiting/`:** `Interfaces/IRateLimitMetrics.cs`, `Interfaces/IDistributedRateLimiter.cs` (future), `Models/{RateLimitOptions,RateLimitPolicy,RateLimitKeyStrategy,RateLimitStats}.cs`, `Notifications/{RateLimitExceededNotification,RateLimitNearLimitNotification}.cs`, `RedisRateLimiter.cs` (future).
- **New files in `src/Merchello/`:** `Middleware/{RateLimitMiddleware,RateLimitMiddlewareExtensions}.cs`, `Filters/RateLimitActionFilter.cs`, `Attributes/RateLimitAttribute.cs`.
- **Testing:** extend `src/Merchello.Tests/RateLimiting/` with `RateLimitMiddlewareTests` (allowed under limit, `429` + headers + `Retry-After` on exceed, CIDR/exact whitelist, all `RateLimitKeyStrategy` modes, near-limit/exceeded notifications), `RateLimitActionFilterTests`, `RateLimitMetricsTests`, and migration regression tests for all existing callers.

| Phase | Scope | Effort |
| --- | --- | --- |
| 1 | Config model (`RateLimitOptions`, `RateLimitPolicy`, `RateLimitKeyStrategy`), `RateLimitMiddleware`, IP + CIDR whitelisting *(MVP Quick Start: bind `Merchello:RateLimiting` + register middleware)* | Low |
| 2 | `RateLimitAttribute` & `RateLimitActionFilter` | Low |
| 3 | `Session` (`Constants.Cookies.BasketId`), `Customer`, `ApiKey`, `IpAndEndpoint`, `Global` key strategies | Medium |
| 4 | RFC 6585 response headers & `IRateLimitMetrics` / `RateLimitStats` | Low |
| 5 | `RateLimitExceededNotification`, `RateLimitNearLimitNotification`, alert handlers | Low |
| 6 | Migrate all existing ad-hoc callers (9 `IRateLimiter` sites + `"downloads"` policy) to config-driven policies | Low |
| 7 | `IDistributedRateLimiter` + `RedisRateLimiter` (Lua atomic increment/expiry) | Medium |
