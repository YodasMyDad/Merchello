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

`ICacheService` (`CacheService`) wraps Umbraco's `AppCaches.RuntimeCache` and automatically broadcasts `RemoveAsync` and `RemoveByTagAsync` invalidations across load-balanced nodes via Umbraco's `DistributedCache` (`MerchelloCacheRefresher` and `IServerMessenger`). You can also trigger explicit broadcasts via [`DistributedCacheExtensions`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Caching/Extensions/DistributedCacheExtensions.cs):

| Method / Payload | RuntimeCache Cleared on Every Node |
| --- | --- |
| `RemoveAsync(key)` / `ClearMerchelloCacheKey(key)` (`Key`) | Exact cache key |
| `RemoveByTagAsync(tag)` (`Tag` + tracked `Keys`) | Tracked keys + regex `^{tag}` + store-partitioned `^merchello:s:[0-9a-fA-F]{32}:{domain}` + mapped prefix via `MerchelloCacheRefresher.ResolvePrefixForTag(tag)` + cascading domain clears |
| `ClearMerchelloCache(prefix)` (`Prefix`, e.g., `"exchange-rates"`, `"locality"`) | Both `^merchello:{prefix}:` **and** store-partitioned `^merchello:s:[0-9a-fA-F]{32}:{prefix}:` |
| `ClearAllMerchelloCache()` (`ClearAll = true`) | Both `^merchello:` **and** `^shipping-quote:` |

When a tag is invalidated (locally via `CacheService.RemoveByTagAsync` or remotely via `MerchelloCacheRefresher`), `MerchelloCacheRefresher.ResolvePrefixForTag(tag)` maps all **17** tag patterns to their real key prefixes (and `ClearByTagPatterns` applies both global and store-partitioned `^merchello:s:[0-9a-fA-F]{32}:{domain}` regexes):

- **Non-matching / short tags:** `merchello-exchange-rates` → `merchello:exchange-rates:`, `shipping-quotes` → `shipping-quote:` *(automatically invalidated by `ShippingProviderManager` whenever a shipping provider is saved, toggled, or deleted)*, `merchello:tax` → `merchello:tax-rate:`, `protocols` → `merchello:protocols:`, `protocol:{alias}` → `merchello:protocols:manifest:{alias}`, `locations` → `merchello:AvailableCountries`, `upsells` → `merchello:upsells:`
- **Standard domain tags:** `merchello:stores`, `merchello:markets`, `merchello:price-lists`, `merchello:translations`, `merchello:catalog`, `merchello:search`, `merchello:reviews`, `merchello:redirects`, and `merchello:sitemap` → their matching `Constants.CacheKeys.*Prefix` (`merchello:{domain}:`)
- **Store-partitioned tags:** `merchello:s:{storeId:N}` / `merchello:s:{storeId:N}:{domain}` → ensures trailing `:` prefix match

**Cascading tag invalidations (`MerchelloCacheRefresher.ClearByTagPatterns`):**

- `merchello:stores` (`StoreDirectory`) also clears `merchello:s:*:catalog:allowed-products`, `merchello:s:*:warehouses:allowed-warehouses`, global + store-partitioned `sitemap:`, and `merchello:AvailableCountries:subset:`
- `merchello:translations` also clears global + store-partitioned `sitemap:` and `catalog:`
- `merchello:store-settings` also clears global + store-partitioned `sitemap:`
- `shipping-quotes` also clears store-partitioned `merchello:s:*:shipping-quote:`
- `locations` also clears store-partitioned `merchello:s:*:locations:`
- Store-scoped tags (`merchello:s:{storeId:N}*`) also clear `merchello:AvailableCountries:subset:.*{storeId:N}`

## Verified Cache Keys, Multi-Store Partitioning & Tags

Canonical constants live in [`Constants.CacheKeys`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs), [`Constants.CacheTags`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Constants.cs), and [`StoreCacheKeyHelper`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Caching/StoreCacheKeyHelper.cs):

### Multi-Store Cache Key Isolation (`StoreCacheKeyHelper`)

All store-scoped caches partition keys and tags by `storeId` so multi-store configurations, markets, price lists, translations, catalog views, reviews, redirects, sitemaps, and search results never leak across stores:

- **Key:** `StoreCacheKeyHelper.BuildKey(storeId, domain, key)` → `merchello:s:{storeId:N}:{domain}:{key}`
- **Domain tag:** `StoreCacheKeyHelper.BuildTag(storeId, domain)` → `merchello:s:{storeId:N}:{domain}`
- **Store-wide tag:** `StoreCacheKeyHelper.BuildStoreTag(storeId)` → `merchello:s:{storeId:N}`

### Distributed Invalidation Handler (`MerchelloProviderCacheInvalidationHandler`)

[`MerchelloProviderCacheInvalidationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Caching/Handlers/MerchelloProviderCacheInvalidationHandler.cs) subscribes to `MerchelloCacheRefresherNotification` and coordinates four node-local cache/provider updates across clustered instances:

1. **Tag-tracking sync:** Calls `CacheService.ClearLocalTrackingForDistributedPayloads(payloads)` so subscriber nodes evict remote-only tagged keys and drop stale tag mappings.
2. **Store runtime settings snapshot eviction:** Clears `MerchelloStoreSettingsService`'s process-local runtime snapshot cache on `ClearAll`, `merchello:store-settings`, `merchello:stores`, or any `merchello:s:*` store-partitioned tag.
3. **Protocol signing key cache clear:** Calls `ISigningKeyStore.ClearCache()` on `ClearAll` or `"protocols"`.
4. **Search provider refresh & incremental index sync:** Refreshes `SearchProviderManager` **only** when `ClearAll == true`, `Tag == "providers"`, or `Tag == "search-providers"` (`SearchProviderManager.SearchProvidersCacheTag`)—intentionally ignoring `Constants.CacheTags.Search` (`"merchello:search"`) so high-frequency catalog/search invalidations never tear down the active search provider—and dispatches remote incremental index/remove/rebuild sync payloads from other nodes off-thread via `ExecutionContext.SuppressFlow()` + `Task.Run(...)`.

### Core Cache Keys & Tags Table

| Prefix / Key | Tag | Purpose | Source |
| --- | --- | --- | --- |
| `merchello:exchange-rates:` | `merchello-exchange-rates` | Currency exchange rates *(prefix mapped via `ResolvePrefixForTag`)* | `Constants.CacheKeys` |
| `shipping-quote:` | `shipping-quotes` | Dynamic carrier rate quotes *(prefix mapped via `ResolvePrefixForTag`)* | `Constants.CacheKeys` |
| `merchello:locality:` / `merchello:locality:regions:` | `merchello:locality:` | Countries and regions | `Constants.CacheKeys` |
| `merchello:tax-rate:` | `merchello:tax` | Tax rate lookups by country/region *(prefix mapped via `ResolvePrefixForTag`)* | `Constants.CacheKeys` |
| `merchello:store-settings:` | `merchello:store-settings` | Runtime store configuration *(30m TTL with negative caching)* | `Constants.CacheKeys` |
| `merchello:stores:` | `merchello:stores` | Multi-store directory and domain routing lookups | `Constants.CacheKeys` |
| `merchello:markets:` / `merchello:price-lists:` | `merchello:markets` / `merchello:price-lists` | Regional Markets and fixed per-currency Price Lists | `Constants.CacheKeys` |
| `merchello:translations:` | `merchello:translations` | Catalog, shipping, and email translations | `Constants.CacheKeys` |
| `merchello:catalog:` / `merchello:search:` | `merchello:catalog` / `merchello:search` | Headless catalog projections and search query responses | `Constants.CacheKeys` |
| `merchello:reviews:` | `merchello:reviews` | Product review summaries, carousels, and storefront pages | `Constants.CacheKeys` |
| `merchello:redirects:` | `merchello:redirects` | Active product URL 301/302 redirect lookup map | `Constants.CacheKeys` |
| `merchello:sitemap:` | `merchello:sitemap` | Generated XML product sitemap pages and index | `Constants.CacheKeys` |
| `merchello:products:google-shopping-taxonomy:` | `merchello:products:google-shopping-taxonomy` | Google Shopping taxonomy | `Constants.CacheKeys` |
| `merchello:product-feeds:{feedId}:*` / `merchello:product-feeds:auto-discount-merchant-ids` | `merchello:product-feeds:{feedId}` / `merchello:product-feeds:auto-discount-merchant-ids` | Rendered product/promotions feed files and Google Auto Discount merchant ID index | `ProductFeedService` |
| `merchello:protocols:manifest:` / `capabilities:` / `signing-keys` / `agent-profile:` | `protocols` / `protocol:{alias}` | UCP manifests, capabilities, ES256 keys, agent profiles *(prefix mapped via `ResolvePrefixForTag`)* | `ProtocolCacheKeys` |
| `merchello:google-auto-discount:public-keys` | `merchello:google-auto-discount` | Google Auto Discount PV2 signing public keys | `GoogleAutoDiscountService` |
| `merchello:upsells:active` *(+ store-partitioned `merchello:s:{storeId:N}:upsells:active`)* | `upsells` | Active upsell rules *(prefix mapped via `ResolvePrefixForTag`)* | `UpsellService` |

Other scoped storage conventions:
- **Checkout session keys:** `MerchelloCheckout_` prefix (`Constants.CacheKeys.CheckoutSessionPrefix`) and `"Basket"` (`BasketSessionKey`).
- **Per-request `HttpContext.Items` keys:** `merchello:Basket`, `merchello:DisplayContext`, `merchello:ShippingLocation`, `merchello:CurrencyOverride`, `merchello:AvailableCountries`.
- **Payment idempotency:** [`PaymentIdempotencyService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/PaymentIdempotencyService.cs) does **not** use `ICacheService`; it combines durable database uniqueness on `Payment.IdempotencyKey` with a static in-memory `ConcurrentDictionary` (5-minute TTL) for atomic in-flight request locking.

## Implementation Notes & Best Practices

- `CacheService` uses async per-key `SemaphoreSlim` stampede coalescing (no sync-over-async blocking) and bounded TTL-aware tag tracking (`MaxTrackedKeys = 50,000`).
- Follow `merchello:{domain}:{identifier}` for new keys and define constants rather than repeating literal strings.
- Never share cache keys across users/sessions; include user, currency, or location identifiers in the key.
- Prefer `ICacheService.RemoveAsync` / `RemoveByTagAsync` (or `DistributedCacheExtensions` for prefix/full clears) so mutations invalidate caches across load-balanced nodes automatically.

## Related Topics

- [Background Jobs](../background-jobs/background-jobs.md)
- [Store Settings](../store-configuration/store-settings.md)
- [Internal Events, Jobs & Caching Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
