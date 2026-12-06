---
description: How Merchello protects downloads, UCP protocol endpoints, checkout sign-in, discount codes, webhooks, and upsell tracking with ASP.NET Core Rate Limiter policies and IRateLimiter.
---

# Rate Limiting

Merchello uses two rate-limiting mechanisms to protect sensitive storefront, checkout, webhook, and protocol endpoints:

1. **ASP.NET Core Rate Limiter policies (`"downloads"` and `"ucp"`)** — fixed-window HTTP middleware policies registered via `AddRateLimiter` in [`MerchelloBuilderExtensions.Host.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Host.cs).
2. **`IRateLimiter` (`AtomicRateLimiter`)** — singleton in-memory rate limiter registered in [`MerchelloBuilderExtensions.Services.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Services.cs) for fine-grained per-key throttling inside services and controllers.

## ASP.NET Core Rate Limiter Policies

Registered in `MerchelloBuilderExtensions.Host.cs` (`options.RejectionStatusCode = 429`) and applied via `[EnableRateLimiting("...")]`:

| Policy | Applied To | Partition Key | Permit Limit | Window | Queue (`OldestFirst`) |
| --- | --- | --- | ---: | --- | ---: |
| `"downloads"` | `DownloadsController.Download` (`GET /api/merchello/downloads/{token}`) | Authenticated username (`user:{name}`) or IP (`ip:{ip}`) | `30` | `1 minute` | `5` |
| `"ucp"` | UCP protocol endpoints (`/api/v1/...`) | `UCP-Agent` header (`ucp-agent:{header}`) or IP (`ucp-ip:{ip}`) | `120` | `1 minute` | `10` |

## Application Rate Limiter (`IRateLimiter`)

Registered as a singleton (`IRateLimiter` → `AtomicRateLimiter`) in `MerchelloBuilderExtensions.Services.cs`:

```csharp
public interface IRateLimiter
{
    RateLimitResult TryAcquire(string key, int maxAttempts, TimeSpan window);
    int GetCurrentCount(string key);
    void Reset(string key);
}
```

### `RateLimitResult`

| Property | Type | Description |
| --- | --- | --- |
| `IsAllowed` | `bool` | Whether the permit was acquired |
| `CurrentCount` | `int` | Attempt count in the current window (including this call) |
| `MaxAttempts` | `int` | Configured window limit |
| `RetryAfter` | `TimeSpan?` | Time remaining until the window resets (set only when denied) |

### Internal Design

- **`AtomicRateLimiter`:** Manages a `ConcurrentDictionary<string, RateLimitBucket>` and runs a background `Timer` every **5 minutes** to purge expired buckets.
- **`RateLimitBucket`:** Uses a per-bucket `lock` for atomic check-and-increment without global contention. Implements a **fixed window per key**: when `DateTime.UtcNow >= expiry`, the count resets to `1` and a new window starts (`now + window`); otherwise the count increments.

!!! note "In-Memory Scope"
    `AtomicRateLimiter` stores buckets in process memory. In multi-instance deployments, limits are enforced per server instance.

## Built-In `IRateLimiter` Usage

| Flow | Component | Key Pattern | Limit |
| --- | --- | --- | --- |
| Discount code validation | `CheckoutDiscountService` | `discount-code-attempts:{basketId}` | 5 / 1 min (`429`) |
| Payment session creation | `PaymentService` | `payment_rate_{invoiceId}` | 10 / 1 min |
| Payment webhooks | `WebhookSecurityService` | `webhook_rate_{providerAlias}_{ip}` | 60 / 1 min (`429`) |
| Address lookup suggestions | `CheckoutApiController` | `address-lookup:suggestions:{ip}` | 30 / 1 min (`429`) |
| Address lookup resolve | `CheckoutApiController` | `address-lookup:resolve:{ip}` | 20 / 1 min (`429`) |
| Checkout sign-in (IP) | `CheckoutApiController` | `checkout-sign-in-ip:{ip}` | 30 / 5 min (`429`) |
| Checkout sign-in (IP + email) | `CheckoutApiController` | `checkout-sign-in:{ip}:{email}` | 10 / 5 min (`429`) |
| Password reset requests | `CheckoutApiController` | `forgot-password:{ip}` | 5 / 15 min *(returns `200` to prevent enumeration)* |
| Reset token validation | `CheckoutApiController` | `checkout-reset-validate:{ip}` | 10 / 1 min (`429`) |
| Password reset submission | `CheckoutApiController` | `checkout-reset-password:{ip}` | 10 / 1 min (`429`) |
| Abandoned cart recovery & validation | `CheckoutApiController` | `cart-recovery:{ip}` | 10 / 1 min (`429`) |
| Client checkout logging | `CheckoutLogApiController` | `checkout-log:{ip}` | 20 / 1 min *(silently returns `204`)* |
| Upsell analytics event batching | `StorefrontUpsellController` | `upsell-events:{ip}` | 60 / 1 min (`429`) |

## Custom Usage Example

```csharp
[HttpPost("verify-code")]
public IActionResult VerifyCode(string code, Guid sessionId)
{
    var key = $"verify-code:{sessionId}";
    var limit = rateLimiter.TryAcquire(key, maxAttempts: 5, window: TimeSpan.FromMinutes(15));

    if (!limit.IsAllowed)
    {
        Response.Headers.RetryAfter = Math.Ceiling(limit.RetryAfter?.TotalSeconds ?? 60).ToString("F0");
        return StatusCode(StatusCodes.Status429TooManyRequests, new
        {
            message = "Too many attempts. Please try again later.",
            retryAfterSeconds = limit.RetryAfter?.TotalSeconds
        });
    }

    // Optional: clear counter after a valid submission
    if (IsValid(code))
        rateLimiter.Reset(key);

    return Ok();
}
```

Use `rateLimiter.GetCurrentCount(key)` to inspect the active count without consuming an attempt.

## Key Files

| File | Description |
| --- | --- |
| `src/Merchello.Core/Shared/RateLimiting/Interfaces/IRateLimiter.cs` | Rate limiter contract |
| `src/Merchello.Core/Shared/RateLimiting/AtomicRateLimiter.cs` | Singleton implementation & 5-min cleanup |
| `src/Merchello.Core/Shared/RateLimiting/RateLimitBucket.cs` | Per-key lock and fixed-window counter |
| `src/Merchello.Core/Shared/RateLimiting/Models/RateLimitResult.cs` | Result model (`Allowed` / `RateLimited`) |
| `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Host.cs` | `"downloads"` and `"ucp"` ASP.NET Core policies |
| `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Services.cs` | `IRateLimiter` singleton registration |

## Related Guides

- [Checkout API Reference](../api/checkout-api.md)
- [Storefront API Reference](../api/storefront-api.md)
- [Webhook API](../api/webhook-api.md)
- [Universal Commerce Protocol](../ucp/ucp-overview.md)
