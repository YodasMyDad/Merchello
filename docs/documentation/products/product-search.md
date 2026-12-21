---
title: Headless Catalog API, Product Search & Umbraco Search
description: Public cached Storefront Catalog endpoints, built-in relevance & merchandising sorts, Umbraco Backoffice Global Search, and the native Umbraco Search (Umbraco.Cms.Search.Core) provider.
---

# Headless Catalog API & Product Search

Modern storefronts—whether server-rendered Razor or headless React/Next.js/Vue SPAs—need fast, relevance-ranked product search, faceted filtering, and market/language-aware catalog JSON without hand-coding custom controllers.

Merchello provides a **cached Public Headless Catalog API** (`/api/merchello/storefront/catalog/*`), **Umbraco Backoffice Global Search** across your store entities, and a **pluggable `ISearchProvider` architecture** shipping with built-in **Database** and **Lucene (BM25)** search providers plus the optional **`Umbraco.Community.Merchello.Search`** companion package built on Umbraco's new `Umbraco.Cms.Search.Core` (`IIndexer`/`ISearcher`) abstractions.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-providers/edit/providers/view/search</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Search Providers Management in Providers Workspace](../assets/screenshots/backoffice-search-providers.png){ loading=lazy }

<figcaption><strong>Pluggable Search Backends:</strong> Switch between zero-index Database Search, built-in Lucene BM25, Umbraco Search, or custom external providers with one-click index rebuilds under <strong>Providers &rarr; Search</strong>.</figcaption>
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

## Catalog & Search Architecture

```mermaid
flowchart LR
    Client["Razor Storefront / Next.js / Mobile App\n(X-Merchello-Store + Accept-Language)"] --> API["StorefrontCatalogApiController\n/api/merchello/storefront/catalog/*"]
    API --> Cache["ICacheService\nStore & Culture Partitioned Cache"]
    Cache --> Svc["IProductSearchService & IStorefrontCatalogService"]
    Svc --> Active{"Active ISearchProvider"}
    Active --> Lucene["Built-In LuceneSearchProvider\n(BM25 + Stemming + Fuzzy + Facets)"]
    Active --> Db["Built-In DatabaseSearchProvider\n(Unbounded SQL + Stemming + Fuzzy)"]
    Active --> UmbSearch["Umbraco.Community.Merchello.Search\n(Umbraco.Cms.Search.Core: Examine / Elasticsearch / Typesense / Algolia)"]
    Active --> Custom["Custom Provider\n(SearchProviderBase)"]
    Events["Product / Stock / ReviewApproved /\nOrderCompleted Notifications"] --> Indexer["SearchIndexNotificationHandler\nIncremental Real-Time Sync"]
```

## Built-In Relevance & Merchandising Sorts

Both built-in providers (`database` and `lucene`) share Merchello's zero-dependency text analyzer and full catalog scoring with **no 2,000-product truncation ceiling**:

- **Stop-word stripping:** Common filler words (`"for"`, `"the"`, `"with"`, etc.) are stripped automatically (falling back safely if the entire query consists of stop words).
- **Plural & inflection stemming:** Queries such as `"hoodies"` → `"Hoodie"`, `"accessories"` → `"Accessory"`, `"scarves"` → `"Scarf"`, `"dresses"` → `"Dress"`, and `"running"` → `"Run"` match automatically.
- **Typo tolerance (Damerau-Levenshtein):** Single-character substitutions, omissions, and adjacent transpositions (`"hoddie"` → `"Hoodie"`, `"jakcet"` → `"Jacket"`, `"mernio"` → `"Merino"`) fall back cleanly while protecting short words and numeric SKUs from false positives.
- **Merchandising sort options (`sortBy`):** Supported across `/api/merchello/storefront/catalog/search`, `/api/merchello/storefront/catalog/products`, and all `ISearchProvider` implementations:

| `sortBy` Value | Behavior |
| --- | --- |
| `relevance` | Best text relevance match (default when `q` is supplied) |
| `price-asc` / `price-desc` | Lowest / highest variant price |
| `name-asc` / `name-desc` | Alphabetical A–Z / Z–A (localized when culture is active) |
| `bestselling` | Highest completed-order unit sales (store-scoped; excludes cancelled/deleted orders) |
| `newest` / `oldest` | Most recently / earliest created products |
| `featured` | Collection merchandising `SortOrder` (respecting active `collectionId` when provided) |
| `rating` | Highest approved review average rating (tie-broken by approved review count; see [Product Reviews & Ratings](./product-reviews.md)) |

## Public Headless Catalog Endpoints

Every endpoint respects `X-Merchello-Store`, `Accept-Language`, active **Market / Fixed Price List** display pricing, and **Product Publishing Lifecycle** (`Status == Active` within optional `PublishAtUtc`/`UnpublishAtUtc` windows):

| Endpoint | Purpose |
| --- | --- |
| `GET /api/merchello/storefront/catalog/products` | Paginated catalog listing with collection, product type, filter, price range, and sort parameters |
| `GET /api/merchello/storefront/catalog/products/{slugOrId}` | Full product detail with localized copy, variants, add-ons, personalization inputs, bundles, and subscriptions |
| `GET /api/merchello/storefront/catalog/search?q=...` | Relevance-ranked search via the active `ISearchProvider` with facet counts and merchandising sorts |
| `GET /api/merchello/storefront/catalog/search/suggest?q=...` | Autocomplete typeahead suggestions from the active `ISearchProvider` |
| `GET /api/merchello/storefront/catalog/collections` | Localized product collections |
| `GET /api/merchello/storefront/catalog/collections/{slug}` | Single localized collection detail with resolved cover image URL, SEO metadata, and default sort order |
| `GET /api/merchello/storefront/catalog/collections/{slug}/products` | Paginated products belonging to a collection |
| `GET /api/merchello/storefront/catalog/product-types` | Available product types |
| `GET /api/merchello/storefront/catalog/filters` | Filter groups and localized filter values |

## Umbraco Backoffice Global Search

Merchello registers a native **Merchello** tab inside Umbraco's top-bar Global Search modal (automatically selected when opened from the Merchello section):

- Searches **Products & SKUs**, **Orders / Invoices**, **Customers**, **Discounts** (including bulk coupon code pools), and **Draft Orders** by name, SKU, invoice/draft number, email, discount code, or exact GUID.
- Enforces **Merchello RBAC** (`Merchello.Section` + per-domain `Catalog.Read`, `Orders.Read`, `Customers.Read`, `Discounts.Read`) and active **Multi-Store scoping**, automatically excluding anonymized customers and soft-deleted invoices.
- Clicking any match opens its Merchello workspace directly via Umbraco SPA routing.

## Umbraco Search Integration (`Umbraco.Community.Merchello.Search`)

If your site uses Umbraco's modern **`Umbraco.Cms.Search.Core`** (`IIndexer` / `ISearcher`) ecosystem—whether backed by **Examine**, **Elasticsearch**, **Typesense**, **Algolia**, or **`Umbraco.AI.Search`**—install the optional companion package:

```bash
dotnet add package Umbraco.Community.Merchello.Search
dotnet add package Umbraco.Cms.Search.Provider.Examine
```

Register Umbraco Search in `Program.cs`:

```csharp
builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddSearchCore()
    .AddExamineSearchProvider()
    .AddMerchello()
    .Build();
```

`MerchelloSearchComposer` automatically registers:

- **`UmbracoSearchProvider` (`umbraco-search`):** Preserves store-currency price indexing, indexed `storeIds` multi-store catalog & warehouse isolation, digital & exploded-bundle stock filtering, multi-language `ProductRootTranslation` variations without duplicate hit inflation, `NoIndex`/publish exclusion, per-store merchandising sorts, and incremental updates via `SearchIndexNotificationHandler` (including product, stock, review approval/status/deletion, order completion/cancellation, and collection changes).
- **`Merchello_Products` in Umbraco `Settings → Search`:** Automatically registers `FieldOptions` for all facetable/sortable/range product fields, auto-configures the backing Examine index when `Umbraco.Cms.Search.Provider.Examine` is installed, and binds `MerchelloProductContentChangeStrategy` so you can monitor health/document count and trigger one-click rebuilds from either **Settings → Search** or **Merchello → Configuration & Developer → Providers → Search**.

Optionally customize the index alias:

```csharp
builder.AddMerchelloSearch(options =>
{
    options.IndexAlias = "Custom_Products";
    options.AutoRegisterContentIndex = true;
});
```

## Merchant Setup (Backoffice First)

1. Navigate to **Merchello → Configuration & Developer → Providers → Search** (`/umbraco/section/merchello/workspace/merchello-providers/edit/providers/view/search`; legacy `?tab=search` deep-links auto-redirect here).
2. Activate **`lucene`** (fast in-process BM25 relevance scoring), **`database`** (zero-index SQL search), **`umbraco-search`** (when `Umbraco.Community.Merchello.Search` is installed), or your custom external search provider.
3. Click **Rebuild Search Index** anytime to perform a full catalog reindex (incremental updates happen automatically whenever products, stock, collections, reviews, or orders change).
4. Optional: To restrict public headless catalog endpoints to trusted frontend servers, enable **Require API Key for Headless Catalog** (`MerchelloStore.HeadlessCatalogRequireApiKey`) on your store, create an **MCP Scoped API Key** with `catalog:read` under **Merchello → Configuration & Developer → Store Settings → Integrations & Sync → AI & MCP** *(distinct from M2M Admin API Keys under **Configuration & Developer → API Keys**)*, and send it in the `X-Merchello-Api-Key` header.

## Developer Customization (Custom `ISearchProvider`)

Inherit `SearchProviderBase` (`ISearchProvider`) to integrate Algolia, Meilisearch, Elasticsearch, Typesense, or Azure AI Search directly—including encrypted Backoffice config fields (`GetConfigurationFields`), store-currency indexing, and incremental updates. See the full guide: **[Creating Custom Search Providers](../extending/creating-search-providers.md)**.

## Related Guides

- [Creating Custom Search Providers](../extending/creating-search-providers.md) · [Product Reviews & Ratings](./product-reviews.md)
- [Headless & SPA Guide](../getting-started/headless-spa-guide.md)
- [Widgets Overview](../widgets/index.md) · [Web Components Reference](../widgets/web-components.md)
- [Multi-Language & Localization](../global-commerce/multi-language.md) · [Extension Manager](../extending/extension-manager.md)
