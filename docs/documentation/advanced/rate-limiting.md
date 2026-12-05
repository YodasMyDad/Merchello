# Rate Limiting

Merchello uses two rate-limiting mechanisms to protect sensitive endpoints:

1. **ASP.NET Core Rate Limiter (`"downloads"` policy)** — fixed-window HTTP middleware policy protecting digital download endpoints.
2. **`IRateLimiter` (`AtomicRateLimiter`)** — singleton in-memory rate limiter for fine-grained per-key throttling inside services and controllers.

## ASP.NET Core `"downloads"` Policy

Registered in `Startup.cs` via `AddRateLimiter` and applied with `[EnableRateLimiting("downloads")]` on `DownloadsController.Download` (`GET /api/merchello/downloads/{token}`):

- **Algorithm:** Fixed window
- **Permit limit:** `30` requests per `1 minute`
- **Queue:** `5` requests (`QueueProcessingOrder.OldestFirst`)

## Application Rate Limiter (`IRateLimiter`)

Registered as a singleton (`IRateLimiter` → `AtomicRateLimiter`):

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
| Discount code validation | `CheckoutDiscountService` | `discount-code-attempts:{basketId}` | 5 / 1 min |
| Payment session creation | `PaymentService` | `payment_rate_{invoiceId}` | 10 / 1 min |
| Payment webhooks | `WebhookSecurityService` | `webhook_rate_{providerAlias}_{ip}` | 60 / 1 min |
| Address lookup suggestions | `CheckoutApiController` | `address-lookup:suggestions:{ip}` | 30 / 1 min |
| Address lookup resolve | `CheckoutApiController` | `address-lookup:resolve:{ip}` | 20 / 1 min |
| Password reset requests | `CheckoutApiController` | `forgot-password:{ip}` | 5 / 15 min |
| Abandoned cart recovery | `CheckoutApiController` | `cart-recovery:{ip}` | 10 / 1 min |
| Client checkout logging | `CheckoutLogApiController` | `checkout-log:{ip}` | 20 / 1 min |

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
| `src/Merchello/Startup.cs` | `"downloads"` policy & `IRateLimiter` registration |
