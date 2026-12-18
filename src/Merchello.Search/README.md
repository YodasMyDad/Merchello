# Merchello Search

Native [Umbraco Search (`Umbraco.Cms.Search.Core`)](https://github.com/umbraco/Umbraco.Cms.Search) provider for **Merchello** on Umbraco v17 LTS, v18 & v19.

## What's Included

- **`UmbracoSearchProvider` (`ISearchProvider`, key: `umbraco-search`):** Plugs into Merchello's `ISearchProviderManager` so your storefront catalog search, facets, suggestions, and incremental product updates run against Umbraco's new `IIndexer` / `ISearcher` abstractions rather than legacy `IExamineManager`.
- **Provider-Agnostic Backends:** Works seamlessly with `Umbraco.Cms.Search.Provider.Examine` or any swapped Umbraco Search provider (Elasticsearch, Typesense, Algolia, or `Umbraco.AI.Search`) without rewriting storefront code.
- **Commerce Fidelity Preserved:**
  - **Store-currency indexing:** `minPrice` and `maxPrice` are strictly indexed in store currency so display-currency conversion and Markets price lists never drift.
  - **Multi-store isolation:** Indexes `storeIds` for store catalog allow-lists (`MerchelloStoreProduct`) and honors warehouse stock allow-lists (`MerchelloStoreWarehouse`), including digital products and `ExplodeComponents` bundles.
  - **Publishing & SEO fidelity:** Automatically deletes unpublished, scheduled-future, expired, archived, or `NoIndex` products from the index.
  - **Multi-language variations:** Indexes every `ProductRootTranslation` as a culture-scoped Umbraco Search variation without duplicate hit/facet inflation so localized queries match translated titles and descriptions.
  - **Merchandising sorts & facets:** Automatically registers `FieldOptions` for all facetable/sortable/range fields supporting `relevance`, `price-asc`, `price-desc`, `name-asc`, `name-desc`, `bestselling`, `newest`, `oldest`, `featured`, and `rating` sorts plus Product Type, Collection, and Filter facets.
  - **Incremental updates:** Wired directly into Merchello's `SearchIndexNotificationHandler` (product, inventory, collection, review status/approval/deletion, and completed/cancelled order updates).
- **Umbraco `Settings > Search` Dashboard Integration:** Automatically configures the backing Examine index (when `Umbraco.Cms.Search.Provider.Examine` is installed) and registers the `Merchello_Products` index with `MerchelloProductContentChangeStrategy` so merchants can inspect document count/health and trigger one-click rebuilds from Umbraco's Search dashboard or Merchello's `Store Settings > Search Providers` tab.

## Version Compatibility

| `Umbraco.Community.Merchello.Search` | Target Framework | Umbraco CMS | `Umbraco.Cms.Search.Core` |
| --- | --- | --- | --- |
| **`2.x`** | `net10.0` | `[17.4.0, 18.0.0)` | `[17.2.0, 18.0.0)` |
| **`3.x`** | `net10.0` | `[18.0.0, 19.0.0)` | `[18.0.0, 19.0.0)` |
| **`4.x`** | `net11.0` | `[19.0.0, 20.0.0)` | Built into Umbraco 19 Core |

## Installation & Setup

Install alongside `Umbraco.Community.Merchello` and your chosen Umbraco Search backend (for example `Umbraco.Cms.Search.Provider.Examine`):

```bash
dotnet add package Umbraco.Community.Merchello.Search --version 2.*
dotnet add package Umbraco.Cms.Search.Provider.Examine --version 17.*
```

In `Program.cs`, register Umbraco Search core and your search backend:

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

`MerchelloSearchComposer` auto-registers `UmbracoSearchProvider`, its `FieldOptions`, the `Merchello_Products` index, and the backing Examine index (when Examine is installed). Activate **Umbraco Search** under **Merchello > Store Settings > Search Providers** and click **Rebuild Index** (or rebuild `Merchello_Products` from **Settings > Search**).

To customize the index alias or disable auto-registration:

```csharp
builder.AddMerchelloSearch(options =>
{
    options.IndexAlias = "Custom_Products";
    options.AutoRegisterContentIndex = true;
});
```

Full documentation: [Headless Catalog API & Product Search](https://YodasMyDad.github.io/Merchello/products/product-search/).
