---
title: Headless Catalog API & Product Search
description: Public cached Storefront Catalog endpoints and pluggable ISearchProvider architecture with built-in Database and BM25/Lucene search providers.
---

# Headless Catalog API &amp; Product Search

Modern storefronts—whether server-rendered Razor or headless React/Next.js/Vue SPAs—need fast, relevance-ranked product search, faceted filtering, and market/language-aware catalog JSON without hand-coding custom controllers.

Merchello provides both a **cached Public Headless Catalog API** (`/api/merchello/storefront/catalog/*`) and a **pluggable `ISearchProvider` architecture** shipping with built-in **Database** and **Lucene (BM25)** search providers—while letting agencies swap in Algolia, Meilisearch, or Elasticsearch cleanly through `ExtensionManager`.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root?tab=search</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Search Providers Management in Store Settings](../assets/screenshots/backoffice-search-providers.png){ loading=lazy }

<figcaption><strong>Pluggable Search Backends:</strong> Switch between zero-index Database Search, built-in Lucene BM25, or custom external providers with one-click index rebuilds.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Live Product Search Autocomplete Widget](../assets/screenshots/storefront-product-search.png){ loading=lazy }

<figcaption><strong>Instant Storefront Search:</strong> Drop in <code>&lt;merchello-product-search&gt;</code> to get debounced autocomplete chips, thumbnails, live prices, and stock badges powered by your active search provider.</figcaption>
</figure>
</div>

## Catalog &amp; Search Architecture

```mermaid
flowchart LR
    Client["Razor Storefront / Next.js / Mobile App\n(X-Merchello-Store + Accept-Language)"] --> API["StorefrontCatalogApiController\n/api/merchello/storefront/catalog/*"]
    API --> Cache["ICacheService\nStore &amp; Culture Partitioned Cache"]
    Cache --> Svc["IProductSearchService &amp; IStorefrontCatalogService"]
    Svc --> Active{"Active ISearchProvider"}
    Active --> Lucene["Built-In LuceneSearchProvider\n(BM25 Relevance + Fuzzy + Facets)"]
    Active --> Db["Built-In DatabaseSearchProvider\n(Zero-Index SQL Fallback)"]
    Active --> Custom["Custom Provider\n(Algolia / Meilisearch / Elasticsearch)"]
    Events["ProductCreated / Saved / Deleted\nNotifications"] --> Indexer["SearchIndexNotificationHandler\nIncremental Real-Time Sync"]
```

## Public Headless Catalog Endpoints

Every endpoint respects `X-Merchello-Store`, `Accept-Language`, active **Market / Fixed Price List** display pricing, and **Product Publishing Lifecycle** (`Status == Active` within optional `PublishAtUtc`/`UnpublishAtUtc` windows):

| Endpoint | Purpose |
| --- | --- |
| `GET /api/merchello/storefront/catalog/products` | Paginated catalog listing with collection, product type, filter, price range, and sort parameters |
| `GET /api/merchello/storefront/catalog/products/{slugOrId}` | Full product detail with localized copy, variants, add-ons, personalization inputs, bundles, and subscriptions |
| `GET /api/merchello/storefront/catalog/search?q=...` | Relevance-ranked search via the active `ISearchProvider` with facet counts |
| `GET /api/merchello/storefront/catalog/search/suggest?q=...` | Autocomplete typeahead suggestions from the active `ISearchProvider` |
| `GET /api/merchello/storefront/catalog/collections` | Localized product collections |
| `GET /api/merchello/storefront/catalog/collections/{slug}/products` | Paginated products belonging to a collection |
| `GET /api/merchello/storefront/catalog/product-types` | Available product types |
| `GET /api/merchello/storefront/catalog/filters` | Filter groups and localized filter values |

## Merchant Setup (Backoffice First)

1. Navigate to **Merchello &gt; Store Settings &gt; Search Providers**.
2. Activate either **`lucene`** (fast in-process BM25 relevance scoring) or **`database`** (zero-index SQL search), or select your custom external search provider.
3. Click **Rebuild Search Index** anytime to perform a full catalog reindex (incremental updates happen automatically whenever products are created, saved, or deleted).
4. Optional: To restrict public headless catalog endpoints to trusted frontend servers, enable **Require API Key for Headless Catalog** (`MerchelloStore.HeadlessCatalogRequireApiKey`) on your store, create a scoped API key with `catalog:read` under **Merchello &gt; Store Settings &gt; AI &amp; MCP**, and send it in the `X-Merchello-Api-Key` header.

## Developer Customization (Custom `ISearchProvider`)

Inherit `SearchProviderBase` (`ISearchProvider`) to integrate Algolia, Meilisearch, Elasticsearch, Typesense, or Azure AI Search—including encrypted Backoffice config fields (`GetConfigurationFields`), store-currency indexing, and incremental updates. See the full guide: **[Creating Custom Search Providers](../extending/creating-search-providers.md)**.

## Related Guides

- [Creating Custom Search Providers](../extending/creating-search-providers.md)
- [Headless &amp; SPA Guide](../getting-started/headless-spa-guide.md)
- [Widgets Overview](../widgets/index.md) &middot; [Web Components Reference](../widgets/web-components.md)
- [Multi-Language &amp; Localization](../global-commerce/multi-language.md) &middot; [Extension Manager](../extending/extension-manager.md)
