---
description: Use Merchello's tag-based ICacheService cache-aside API and multi-server MerchelloCacheRefresher invalidation.
---

# Caching

Merchello provides cache-aside operations through [`ICacheService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Caching/Services/Interfaces/ICacheService.cs) (wrapping Umbraco's `AppCaches.RuntimeCache` with tag-based invalidation) and multi-server broadcast invalidation via [`MerchelloCacheRefresher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Caching/Refreshers/MerchelloCacheRefresher.cs).

## `ICacheService` API

| Method | Purpose |
| --- | --- |
| `GetOrCreateAsync<T>(key, factory, ttl?, tags?, ct)` | Returns cached item or invokes `factory` and caches result (`ttl` defaults to `DefaultTtlSeconds`) |
| `RemoveAsync(key, ct)` | Evicts a single cache entry and cleans its tag mappings |
| `RemoveByTagAsync(tag, ct)` | Evicts every entry registered under `tag`, plus any key starting with `tag` (legacy regex prefix fallback) |

```csharp
var product = await cacheService.GetOrCreateAsync(
    key: $"merchello:product:{id}",
    factory: ct => productService.GetByIdAsync(id, ct),
    ttl: TimeSpan.FromMinutes(10),
    tags: ["products", $"product:{id}"],
    cancellationToken: ct);

// Invalidate by tag or specific key
await cacheService.RemoveByTagAsync($"product:{id}", ct);
await cacheService.RemoveAsync($"merchello:product:{id}", ct);
```

## Configuration (`Merchello:Cache` -> `CacheOptions`)

```json
{
  "Merchello": {
    "Cache": {
      "DefaultTtlSeconds": 300
    }
  }
}
```

Default TTL is **300 seconds** (5 minutes). Domain-specific TTLs live in their own options classes (e.g., `Merchello:ExchangeRates:CacheTtlMinutes`, `Merchello:Upsells:CacheDurationSeconds`).

## Distributed Cache Invalidation

`ICacheService` (`CacheService`) operates on the local node's `AppCaches.RuntimeCache`. For load-balanced (multi-server) deployments, broadcast invalidations across all servers using [`DistributedCacheExtensions`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Caching/Extensions/DistributedCacheExtensions.cs) on Umbraco's `DistributedCache`, which dispatches `MerchelloCachePayload` through `MerchelloCacheRefresher` and `IServerMessenger`:

| Extension Method | Payload | RuntimeCache Cleared on Every Node |
| --- | --- | --- |
| `ClearMerchelloCache(prefix)` | `Prefix` (domain segment, e.g., `"exchange-rates"`, `"locality"`) | Regex `^merchello:{prefix}:` |
| `ClearMerchelloCacheKey(key)` | `Key` | Exact cache key |
| `ClearAllMerchelloCache()` | `ClearAll = true` | Regex `^merchello:` |

## Verified Cache Keys & Tags

Canonical constants live in [`Constants.CacheKeys`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs#L112) and [`Constants.CacheTags`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs#L125):

| Prefix / Key | Tag | Purpose | Source |
| --- | --- | --- | --- |
| `merchello:exchange-rates:` | `merchello-exchange-rates` | Currency exchange rates | `Constants.CacheKeys` |
| `shipping-quote:` | `shipping-quotes` | Dynamic carrier rate quotes *(not `merchello:shipping:`)* | `Constants.CacheKeys` |
| `merchello:locality:` / `merchello:locality:regions:` | `merchello:locality:` | Countries and regions | `Constants.CacheKeys` |
| `merchello:tax-rate:` | `merchello:tax` | Tax rate lookups by country/region | `Constants.CacheKeys` |
| `merchello:store-settings:` | `merchello:store-settings` | Runtime store configuration | `Constants.CacheKeys` |
| `merchello:products:google-shopping-taxonomy:` | `merchello:products:google-shopping-taxonomy` | Google Shopping taxonomy | `Constants.CacheKeys` |
| `merchello:product-feeds:` | — | Rendered product feeds | `ProductFeedService` |
| `merchello:protocols:manifest:` / `capabilities:` / `signing-keys` / `agent-profile:` | — | UCP manifests, capabilities, ES256 keys, agent profiles | `ProtocolCacheKeys` |
| `merchello:google-auto-discount:public-key` | — | Google auto-discount signing key | `GoogleAutoDiscountService` |
| `merchello:upsells:active` | — | Active upsell rules *(uses `IMemoryCache`)* | `UpsellService` |

Other scoped storage conventions:
- **Checkout session keys:** `MerchelloCheckout_` prefix (`Constants.CacheKeys.CheckoutSessionPrefix`) and `"Basket"` (`BasketSessionKey`).
- **Per-request `HttpContext.Items` keys:** `merchello:Basket`, `merchello:DisplayContext`, `merchello:ShippingLocation`, `merchello:CurrencyOverride`, `merchello:AvailableCountries`.
- **Payment idempotency:** [`PaymentIdempotencyService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/PaymentIdempotencyService.cs) does **not** use `ICacheService`; it combines durable database uniqueness on `Payment.IdempotencyKey` with a static in-memory `ConcurrentDictionary` (5-minute TTL) for atomic in-flight request locking.

## Implementation Notes & Best Practices

- `CacheService` executes async factory delegates synchronously (`.GetAwaiter().GetResult()`) inside Umbraco's synchronous `RuntimeCache.GetCacheItem<T>` API (a known Umbraco platform constraint) and tracks tag-to-key mappings in lock-protected in-memory dictionaries.
- Follow `merchello:{domain}:{identifier}` for new keys and define constants rather than repeating literal strings.
- Never share cache keys across users/sessions; include user, currency, or location identifiers in the key.
- Use `DistributedCacheExtensions` whenever a mutation must invalidate caches across load-balanced nodes.

## Related Topics

- [Background Jobs](../background-jobs/background-jobs.md)
- [Store Settings](../store-configuration/store-settings.md)
- [Internal Events, Jobs & Caching Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
