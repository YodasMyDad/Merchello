---
title: Creating Custom Search Providers
description: Implement SearchProviderBase / ISearchProvider to integrate Algolia, Meilisearch, Elasticsearch, Azure AI Search, or Typesense with Merchello's storefront search, autocomplete, and incremental indexing pipeline.
---

# Creating Custom Search Providers

<p class="merch-lead">
  Merchello ships with <strong>Database Search</strong>, a built-in <strong>Lucene BM25 Inverted Index</strong>, and the official <strong><code>Umbraco.Community.Merchello.Search</code></strong> companion package (<code>UmbracoSearchProvider</code>, powered by <code>Umbraco.Cms.Search.Core</code> for Examine, Elasticsearch, Typesense, Algolia, and <code>Umbraco.AI.Search</code>) — and lets you plug in custom search backends by inheriting <code>SearchProviderBase</code>.
</p>

!!! tip "Use `Umbraco.Community.Merchello.Search` before writing a custom provider"
    If you want to connect Examine, Elasticsearch, Typesense, Algolia, or `Umbraco.AI.Search` via Umbraco's standard search abstractions, install the official **`Umbraco.Community.Merchello.Search`** NuGet package (`UmbracoSearchProvider`) instead of building a provider from scratch. It auto-registers via `MerchelloSearchComposer` and appears alongside **Database** and **Lucene** under **Merchello → Configuration & Developer → Providers → Search**.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-providers/edit/providers/view/search</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Pluggable Search Providers in Providers Workspace](../assets/screenshots/backoffice-search-providers.png){ loading=lazy }

<figcaption><strong>System-Wide Pluggable Search:</strong> Any public <code>SearchProviderBase</code> / <code>ISearchProvider</code> implementation is auto-discovered and selectable under <strong>Merchello &rarr; Configuration &amp; Developer &rarr; Providers &rarr; Search</strong>.</figcaption>
</figure>

## `SearchProviderBase` & `ISearchProvider` Contract

Inherit [`SearchProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Search/Providers/SearchProviderBase.cs) (`ISearchProvider`). `ExtensionManager` discovers your provider automatically (pass `[typeof(MySearchProvider).Assembly]` to `AddMerchello(...)` if in a class library).

| Member | Purpose |
| --- | --- |
| `SearchProviderMetadata Metadata` | `Key` (e.g. `"meilisearch"`), `DisplayName`, `Description`, `Icon`, `SupportsFacets`, `SupportsSuggestions`, `SupportsIncrementalIndexing`. |
| `IReadOnlyList<SearchProviderConfigFieldDto> GetConfigurationFields()` | Declares Backoffice settings fields (e.g. endpoint URL, index name, secret API key — encrypted at rest automatically via `IProviderSettingsProtector`). |
| `Task ConfigureAsync(Dictionary<string, string?>? settings, ct)` | Receives decrypted settings whenever the provider activates or settings change (base class populates `Settings`). |
| `Task<SearchResult> SearchAsync(SearchQuery query, ct)` | Executes full-text, faceted, sorted, paginated product search scoped by `query.StoreId` and `query.Culture`. |
| `Task<IReadOnlyList<string>> SuggestAsync(prefix, maxResults, storeId, culture, ct)` | Returns prefix autocomplete suggestions for `<merchello-product-search>` and `/search/suggest`. |
| `Task IndexProductAsync(Guid productRootId, ct)` | Incrementally indexes or updates one `ProductRoot` when saved or scheduled to publish (`ProductPublishingScheduleJob`). |
| `Task RemoveProductAsync(Guid productRootId, ct)` | Removes a deleted, archived, or unpublished `ProductRoot` from the index. |
| `Task RebuildIndexAsync(ct)` | Full reindex triggered from **Merchello → Configuration & Developer → Providers → Search → Rebuild Search Index**. |
| `Task<SearchIndexStats> GetStatsAsync(ct)` | Reports indexed document count, last rebuilt timestamp, and health status. |

## Example: Custom External Search Provider

```csharp
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;

namespace MyStore.Search;

public sealed class MeilisearchProvider(IHttpClientFactory httpClientFactory) : SearchProviderBase
{
    public override SearchProviderMetadata Metadata => new(
        Key: "meilisearch",
        DisplayName: "Meilisearch",
        Description: "Typo-tolerant external search backed by Meilisearch.",
        Icon: "icon-search",
        SupportsFacets: true,
        SupportsSuggestions: true,
        SupportsIncrementalIndexing: true);

    public override IReadOnlyList<SearchProviderConfigFieldDto> GetConfigurationFields() =>
    [
        new() { Key = "hostUrl", Label = "Meilisearch Host URL", FieldType = "url", IsRequired = true },
        new() { Key = "indexName", Label = "Index Name", FieldType = "text", DefaultValue = "merchello_products", IsRequired = true },
        new() { Key = "apiKey", Label = "Admin API Key", FieldType = "password", IsSensitive = true, IsRequired = true }
    ];

    public override async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var host = Settings.GetValueOrDefault("hostUrl");
        var index = Settings.GetValueOrDefault("indexName") ?? "merchello_products";
        var client = httpClientFactory.CreateClient("Meilisearch");

        // Query external index honoring query.Query, query.StoreId, query.Culture,
        // query.CollectionIds, query.FilterIds, query.MinPrice/MaxPrice, query.SortBy, query.Page/PageSize.
        // Return matching ProductRootIds / hits in store currency; StorefrontCatalogService resolves
        // live Market/Price-List/FX/Gross-VAT display prices on read.
        return new SearchResult { ProviderKey = Metadata.Key, TotalCount = 0, Hits = [] };
    }

    public override async Task<IReadOnlyList<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        Guid? storeId = null,
        string? culture = null,
        CancellationToken ct = default)
    {
        // Return top matching product titles/terms for autocomplete chips
        return [];
    }

    public override Task IndexProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        // Load ProductRoot; skip or remove if !root.IsCurrentlyPublished() || root.NoIndex
        return Task.CompletedTask;
    }

    public override Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default)
        => Task.CompletedTask;

    public override Task RebuildIndexAsync(CancellationToken ct = default)
        => Task.CompletedTask;
}
```

## Critical Invariants for Search Providers

1. **Index Store-Currency Base Prices Only:** Never bake live FX rates or customer-specific B2B Price Lists into your search index—index base `StoreCurrencyCode` values and let `StorefrontCatalogService` apply live Market/Price-List/Tax display math on read.
2. **Respect Publishing & Store Isolation:** Exclude products where `productRoot.IsCurrentlyPublished()` is `false` or `NoIndex == true`, and respect `query.StoreId` allow-lists on multi-store sites so restricted stores never expose unassigned products.
3. **Cache Tag Separation:** `MerchelloProviderCacheInvalidationHandler` reloads `SearchProviderManager` **only** on `"providers"` or `"search-providers"` (never on `Constants.CacheTags.Search`)—invalidate `"merchello:search"` after index updates without restarting the provider.
4. **System-Wide Scope:** Unlike payment or shipping providers, the active search provider is **system-wide** across all stores (each indexed document carries store assignment metadata for filtering).

## Related Guides

- [Headless Catalog & Pluggable Search](../products/product-search.md)
- [Extension Manager](extension-manager.md) · [Caching](../caching/caching.md)
