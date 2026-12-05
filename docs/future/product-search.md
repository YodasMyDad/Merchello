# Product Search System

Pluggable product search architecture supporting full-text search, faceted filtering, autocomplete, relevance sorting, and external search engines (Algolia, Elasticsearch, Meilisearch) behind a single-active provider model.

## Status & Existing Scaffolding

**Status:** Database table, entity, EF mapping, and `DbSet` exist; provider layer, services, notifications, APIs, and UI are unbuilt.

| Layer | Exists Today in `src/` | Unbuilt |
| --- | --- | --- |
| Persistence & EF | `src/Merchello.Core/Search/Models/SearchProviderSetting.cs`, `src/Merchello.Core/Search/Mapping/SearchProviderSettingDbMapping.cs`, `MerchelloDbContext.SearchProviderSettings`, and table `merchelloSearchProviderSettings` in both SQLite (`src/Merchello.Core.Sqlite/Migrations/20260220140323_Initial.cs`) and SQL Server (`src/Merchello.Core.SqlServer/Migrations/20260220140327_Initial.cs`) | No migration needed unless schema changes |
| Providers & Discovery | Shared `ExtensionManager`, `ProviderConfigurationField` (`Shared/Providers`), `IProviderSettingsProtector` (`Tax/Providers/Interfaces`) | `ISearchProvider`, `ISearchProviderManager`, `SearchProviderBase`, `SearchProviderManager`, `DatabaseSearchProvider`, external providers, `Startup.DiscoverProviderAssemblies()` registration |
| Domain, Services & Sync | `ProductRoot` (`RootName`, `Description`, `NoIndex`, `RootUrl`, `Collections`, `ProductType`), `Product` (`Sku`, `Gtin`, `Price`, `AvailableForPurchase`, `CanPurchase`, `Filters`, `ProductWarehouses`), `ProductFilter` / `ProductFilterGroup`, `ProductQueryParameters`, `ProductCreatedNotification` / `ProductSavedNotification` / `ProductDeletedNotification` | `Search/Models/*`, `Search/Dtos/*`, `Search/Factories/SearchResultFactory`, `IProductSearchService` / `ProductSearchService`, `Search/Notifications/*`, `SearchIndexNotificationHandler` |
| Web API & Backoffice UI | `StorefrontApiController`, `MerchelloApiControllerBase`, `Client/src/api/merchello-api.ts` | `SearchApiController`, `SearchProvidersApiController`, `Client/src/search/*`, API client methods |

> **Verified scaffolding divergences from early draft:**
> - `SearchProviderSetting` uses `DateCreated` / `DateUpdated` (UTC, sequential `Guid` default), not `CreateDate` / `UpdateDate`.
> - Mapping file is `SearchProviderSettingDbMapping.cs` (not `SearchProviderDbMapping.cs`), targeting standalone table `merchelloSearchProviderSettings` rather than the consolidated `merchelloProviderConfigurations` TPH table used by implemented providers (Shipping, Payment, Fulfilment, Tax, ExchangeRate, AddressLookup).
> - `ProductDeletedNotification` exposes `ProductId` (`Guid`), not `Product.Id`.

## Capability Scope & Gap Analysis

| Capability | Current Merchello State | Target Scope |
| --- | --- | --- |
| Full-text search | Missing (`ProductQueryParameters.Search` is basic DB name/SKU match) | Provider-backed search over name, description, SKUs, GTINs, attributes |
| Autocomplete | Missing | Prefix autocomplete endpoint (`GET /search/suggest`) |
| Search suggestions | Missing | Spelling / "did you mean" suggestions (`SpellingSuggestions`) |
| Faceted filtering | Partial (`ProductFilter` / `ProductFilterGroup` exist) | Dynamic facet groups with hit counts, selection state, swatch hex/image |
| Relevance sorting | Missing | Provider relevance score + price/name/newest/popularity/best-selling sorts |
| Typo tolerance (fuzzy) | Missing | Capability-flagged per provider (`SupportsFuzzySearch`) |
| Search analytics | Missing | Query timing (`QueryTimeMs`) + future analytics extension point |

## Architecture & Module Layout

Mirrors Merchello's provider architecture (`IShippingProvider`, `IPaymentProvider`, `IAddressLookupProvider`):

`ISearchProvider` -> `SearchProviderBase` -> `DatabaseSearchProvider` (built-in fallback) | `AlgoliaSearchProvider` / `ElasticsearchSearchProvider` (external plugins).

- **Discovery:** Add `typeof(ISearchProvider)` to `Startup.DiscoverProviderAssemblies()` so `ExtensionManager` discovers built-in and external assemblies (unloaded external plugins passed via `AddMerchello(pluginAssemblies)`).
- **Single-active semantics:** At most one provider is marked `IsActive = true` in `merchelloSearchProviderSettings`; activating a key deactivates all others. If none is active, fall back to `"database"`.

| Area | Planned Paths |
| --- | --- |
| Core providers | `src/Merchello.Core/Search/Providers/{Interfaces/{ISearchProvider,ISearchProviderManager},Models/{SearchProviderMetadata,SearchProviderConfiguration,SearchProviderConfigurationField,RegisteredSearchProvider,SearchProviderValidationResult,SearchProviderInfo},BuiltIn/DatabaseSearchProvider,SearchProviderBase,SearchProviderManager}.cs` |
| Core domain & services | `src/Merchello.Core/Search/{Models/{SearchQuery,SearchResult,SearchResultProduct,SearchFacet,SearchFacetValue,SearchSuggestion,SearchSortOption,IndexedProduct,SearchIndexStats},Dtos/{SearchQueryDto,SearchResultDto,SearchResultProductDto,SearchFacetDto,SearchFacetValueDto,SearchSuggestionDto,SearchConfigurationDto},Services/{Interfaces/IProductSearchService,Parameters/SearchParameters,ProductSearchService},Factories/SearchResultFactory,Notifications/{ProductIndexingNotification,ProductIndexedNotification,SearchReindexStartedNotification,SearchReindexCompletedNotification,SearchIndexNotificationHandler}}.cs` |
| Web & Backoffice | `src/Merchello/Controllers/{SearchApiController,SearchProvidersApiController}.cs`; `src/Merchello/Client/src/search/{types/search.types.ts,components/{search-providers-list,search-config}.element.ts,modals/search-provider-config-modal.element.ts,manifest.ts}`; methods in `Client/src/api/merchello-api.ts` |

## Persistence Schema (`merchelloSearchProviderSettings`)

Already migrated in SQLite and SQL Server:

| Column | Type (SQL Server / SQLite) | Constraints / Notes |
| --- | --- | --- |
| `Id` | `uniqueidentifier` / `TEXT` | PK; defaults to `GuidExtensions.NewSequentialGuid` |
| `ProviderKey` | `nvarchar(100)` / `TEXT` | Required; unique index `IX_merchelloSearchProviderSettings_ProviderKey` |
| `IsActive` | `bit` / `INTEGER` | Required; only one row active at a time |
| `SettingsJson` | `nvarchar(max)` / `TEXT` | Nullable JSON bag; protect sensitive values via `IProviderSettingsProtector` |
| `DateCreated` | `datetime2` / `TEXT` | Required; UTC |
| `DateUpdated` | `datetime2` / `TEXT` | Required; UTC |

*Design choice at build time:* Keep the existing `merchelloSearchProviderSettings` table (zero migration) or explicitly consolidate `SearchProviderSetting` into `ProviderConfiguration` (`merchelloProviderConfigurations` TPH) with a paired SQLite + SQL Server migration.

## Provider & Service Contracts

### `ISearchProvider` & `SearchProviderMetadata`

`SearchProviderMetadata` (`record`): `required string Key`, `required string DisplayName`, `string? Icon`, `string? Description`, `string? SetupInstructions`, `bool SupportsFuzzySearch`, `bool SupportsFacets`, `bool SupportsSuggestions`, `bool SupportsRelevanceSort`, `bool IsExternalService`.

| Method | Signature |
| --- | --- |
| Metadata | `SearchProviderMetadata Metadata { get; }` |
| Configuration | `ValueTask<IEnumerable<SearchProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken ct = default)` (or reuse shared `ProviderConfigurationField`) |
| Apply config | `ValueTask ConfigureAsync(SearchProviderConfiguration? configuration, CancellationToken ct = default)` |
| Validate | `Task<SearchProviderValidationResult> ValidateConfigurationAsync(CancellationToken ct = default)` |
| Query | `Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)` |
| Suggestions | `Task<IReadOnlyList<SearchSuggestion>> GetSuggestionsAsync(string prefix, int limit = 10, CancellationToken ct = default)` |
| Facets | `Task<IReadOnlyList<SearchFacet>> GetFacetsAsync(SearchQuery query, CancellationToken ct = default)` |
| Single index | `Task IndexProductAsync(IndexedProduct product, CancellationToken ct = default)` |
| Single remove | `Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default)` |
| Full reindex | `Task ReindexAllAsync(IAsyncEnumerable<IndexedProduct> products, IProgress<int>? progress = null, CancellationToken ct = default)` |
| Clear & stats | `Task ClearIndexAsync(CancellationToken ct = default)`; `Task<SearchIndexStats> GetIndexStatsAsync(CancellationToken ct = default)` |

`ISearchProviderManager`: discovers `ISearchProvider` implementations via `ExtensionManager`, binds persisted `SearchProviderSetting` records into `RegisteredSearchProvider`, gets all/active providers, activates a provider by key (deactivating others), saves/validates settings, and caches configured state cleanly.

### `IProductSearchService`

Facade consumed by controllers and notification handlers; resolves active provider via `ISearchProviderManager`, builds `IndexedProduct` projections (streaming `IAsyncEnumerable<IndexedProduct>` for full reindex), coordinates notifications, and delegates query/index calls:

- `Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)`
- `Task<IReadOnlyList<SearchSuggestion>> GetSuggestionsAsync(string prefix, int limit = 10, CancellationToken ct = default)`
- `Task<IReadOnlyList<SearchFacet>> GetFacetsAsync(SearchQuery query, CancellationToken ct = default)`
- `Task IndexProductAsync(Guid productRootId, CancellationToken ct = default)`
- `Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default)`
- `Task ReindexAllAsync(IProgress<int>? progress = null, CancellationToken ct = default)`
- `Task<SearchIndexStats> GetIndexStatsAsync(CancellationToken ct = default)`
- `Task<SearchProviderInfo?> GetActiveProviderInfoAsync(CancellationToken ct = default)`

## Domain Models & Index Document

- **`SearchSortOption` enum:** `Relevance`, `PriceAsc`, `PriceDesc`, `NameAsc`, `NameDesc`, `Newest`, `Popularity`, `BestSelling`.
- **`SearchQuery`:** `Term?`, `CollectionIds?` (`List<Guid>`), `ProductTypeId?`, `Filters?` (`Dictionary<Guid, List<Guid>>` mapping `FilterGroupId -> FilterIds`), `MinPrice?`, `MaxPrice?`, `InStockOnly?`, `AvailableOnly?`, `SortBy` (default `Relevance`), `SortDescending`, `Page` (`1`), `PageSize` (`20`), `IncludeFacets` (`true`), `WarehouseId?`, `Culture?`.
- **`SearchResult`:** `Products` (`List<SearchResultProduct>`), `TotalCount`, `Page`, `PageSize`, `TotalPages` (computed `Ceiling(TotalCount / (double)PageSize)`), `Facets` (`List<SearchFacet>`), `PriceRange` (`(decimal Min, decimal Max)?`), `QueryTimeMs`, `SpellingSuggestions?` (`List<string>`).
- **`SearchResultProduct`:** `ProductRootId`, `DefaultVariantId`, `Name`, `Sku?`, `Price`, `MinPrice?`, `MaxPrice?`, `ImageUrl?`, `RootUrl?`, `OnSale`, `PreviousPrice?`, `InStock`, `ProductTypeName?`, `CollectionNames`, `VariantCount`, `RelevanceScore?` (`float?`).
- **`SearchFacet` / `SearchFacetValue`:** Facet `{ Id, Name, FacetType = "attribute", Values }`; Value `{ Id, Name, Count, Selected, HexColor?, ImageUrl? }` (mapped from `ProductFilter.HexColour` and `ProductFilter.Image`).
- **`SearchSuggestion`:** `{ Text, Highlighted, ProductCount }`.
- **`SearchIndexStats`:** Index document count, last reindex timestamp, provider key/health metadata.
- **`IndexedProduct`** (canonical payload pushed to external indexers):
  - *Identity:* `ProductRootId`, `DefaultVariantId`.
  - *Full-text:* `Name`, `Description?`, `Skus`, `Gtins`, `ProductTypeName?`, `CollectionNames`, `FilterValues`, `OptionValues`.
  - *Structured filters:* `ProductTypeId`, `CollectionIds`, `FiltersByGroup` (`Dictionary<Guid, List<Guid>>`), `WarehouseIds`.
  - *Pricing (store currency):* `Price`, `MinPrice?`, `MaxPrice?`, `OnSale`, `PreviousPrice?`.
  - *Availability & display:* `AvailableForPurchase`, `InStock`, `TotalStock`, `ImageUrl?`, `RootUrl?`, `VariantCount`.
  - *Sorting & SEO:* `DateCreated`, `SalesCount`, `NoIndex`.

## Built-in & External Providers

### `DatabaseSearchProvider` (Built-in)

- **Metadata:** `Key = "database"`, `DisplayName = "Database Search"`, `Icon = "icon-server"`, `SupportsFacets = true`, `SupportsSuggestions = true`, `SupportsFuzzySearch = false`, `SupportsRelevanceSort = false`, `IsExternalService = false`.
- **Dependencies:** `IEFCoreScopeProvider<MerchelloDbContext>`, `ILogger<DatabaseSearchProvider>`.
- **Query behavior:** Queries `db.RootProducts.AsNoTracking()` with `Products`, `ProductType`, `Collections` (and filters/warehouses when requested). Applies case-insensitive `Term` search (`RootName`, `Description`, variant `Sku`), `CollectionIds`, `ProductTypeId`, `Filters`, `MinPrice`/`MaxPrice` across variants, `AvailableOnly` (`AvailableForPurchase && CanPurchase`), `InStockOnly`, `WarehouseId`, and `NoIndex == false`. Sorts by `PriceAsc`, `PriceDesc`, `NameAsc`, `NameDesc`, `Newest`, or default `RootName` fallback (using SQLite-safe ordering — see pitfalls below). Measures `QueryTimeMs` via `Stopwatch`, paginates (`(Page - 1) * PageSize`), and appends `GetFacetsAsync` when `IncludeFacets == true`.
- **Indexing:** `IndexProductAsync`, `RemoveProductAsync`, `ReindexAllAsync`, and `ClearIndexAsync` are no-ops (`Task.CompletedTask`).

### External Provider Blueprint (`AlgoliaSearchProvider` / `ElasticsearchSearchProvider`)

- **Algolia metadata:** `Key = "algolia"`, `DisplayName = "Algolia"`, `Icon = "icon-search"`, all five capability flags `true`.
- **Algolia config fields:** `applicationId` (required), `apiKey` (Admin API Key, required, `Sensitive = true`), `indexName` (required).
- External providers implement full indexing, suggestions, typo-tolerant fuzzy matching, relevance scoring, and facet aggregation via their vendor SDKs.

## Notifications & Index Synchronization

- **New notifications (`Search/Notifications/`):**
  - `ProductIndexingNotification` (pre-index hook allowing plugins to enrich `IndexedProduct` or cancel indexing).
  - `ProductIndexedNotification` (post-index).
  - `SearchReindexStartedNotification` and `SearchReindexCompletedNotification` (bulk reindex lifecycle).
- **`SearchIndexNotificationHandler`:** Implements `INotificationAsyncHandler<>` for:
  - `ProductCreatedNotification` and `ProductSavedNotification` -> `searchService.IndexProductAsync(notification.Product.Id, ct)`.
  - `ProductDeletedNotification` -> `searchService.RemoveProductAsync(notification.ProductId, ct)`.
  - *Recommended extension:* also handle inventory events (`StockAdjustedNotification`, `StockAllocatedNotification`, `StockReleasedNotification`) when indexing `InStock` / `TotalStock`.
- **Resilience:** Assign post-processing priority (`[NotificationHandlerPriority(1500)]`–`2200`) and catch/log exceptions without rethrowing so catalog mutations never fail if an external search engine is unreachable.

## API Endpoints & Frontend Contract

### Storefront Search (`SearchApiController`)

Expose publicly under the storefront API convention (`/api/merchello/storefront/...` or versioned route) with rate limiting:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/search` | Execute `SearchQueryDto` -> `SearchResultDto` |
| `GET` | `/search/suggest` | Autocomplete prefix suggestions (`prefix`, `limit`) -> `SearchSuggestionDto[]` |
| `GET` | `/search/facets` | Facets for current query -> `SearchFacetDto[]` |

### Backoffice Management (`SearchProvidersApiController` : `MerchelloApiControllerBase`)

Authorized under `/umbraco/api/v1/`:

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/search-providers` | List discovered providers, capabilities, and active state |
| `GET` | `/search-providers/active` | Get currently active provider |
| `PUT` | `/search-providers/{key}/activate` | Activate provider (deactivating all others) |
| `POST` | `/search-providers/reindex` | Trigger full catalog reindex |
| `GET` | `/search-providers/stats` | Return `SearchIndexStats` for active provider |

*Parity with existing provider controllers (e.g., `AddressLookupProvidersApiController`):* also expose `GET /search-providers/{key}/fields`, `PUT /search-providers/{key}/settings`, and `POST /search-providers/{key}/test` for the configuration modal.

### Frontend (`Client/src/search/` & `merchello-api.ts`)

- **Types (`search.types.ts`):** `SearchQueryDto`, `SearchSortOption` (`"relevance" | "price_asc" | "price_desc" | "name_asc" | "name_desc" | "newest" | "popularity" | "best_selling"`), `SearchResultDto`, `SearchResultProductDto`, `SearchFacetDto`, `SearchFacetValueDto`, `SearchSuggestionDto`, `SearchConfigurationDto`.
- **Components:** `search-providers-list.element.ts` (list, activate, reindex trigger, stats), `search-config.element.ts` (overview/settings), `search-provider-config-modal.element.ts` (dynamic fields + test connection), registered via `manifest.ts` and backed by `merchello-api.ts`.

## Constraints, Security & Codebase Pitfalls

1. **SQLite EF aggregate pitfall:** Do **not** rely on untested `OrderBy(p => p.Products.Min(v => v.Price))` / `Max(v => v.DateCreated)` projections against SQLite (`no such function: ef_min`). Follow `ProductService.QueryProductListAsync()` patterns and cover all sort modes with SQLite integration tests.
2. **Multi-currency invariant:** Index and query prices in **store currency** only; convert display prices on the fly via `IStorefrontContextService` / `ICurrencyConversionService` — never store display-currency amounts in search indexes.
3. **Secrets & endpoint security:** Encrypt sensitive `SettingsJson` fields with `IProviderSettingsProtector`, mask secrets in DTOs, require backoffice authorization on `/search-providers/*`, rate-limit public `/search*` endpoints, and clamp `Page >= 1` and `PageSize` (e.g., max `100`).
4. **Cross-boundary type consistency:** Mirror C# DTO names identically in TypeScript (`PascalCase` <-> `camelCase`). Bind `q` cleanly via `[FromQuery(Name = "q")]` if supporting short query strings while keeping canonical property names; include `best_selling` in TS `SearchSortOption`; map `ProductFilter.HexColour` at the service boundary.
5. **Reindex execution & `NoIndex`:** Respect `ProductRoot.NoIndex` so hidden products never leak into storefront results. For large catalogs, run full reindex asynchronously (or via `BackgroundService` + `HostedServiceRuntimeGate` + `IServiceScopeFactory`) rather than holding an HTTP request open.
6. **File & DI standards:** Keep one public type per `.cs` file, create domain objects via factories (`SearchResultFactory`), and use constructor injection only.

## Implementation Sequence

1. Add core search models (`Search/Models/` — one public type per file) and DTOs (`Search/Dtos/`).
2. Add provider contracts (`ISearchProvider`, `ISearchProviderManager`, `SearchProviderBase`, `SearchProviderMetadata`, `RegisteredSearchProvider`, `SearchProviderValidationResult`) and add `ISearchProvider` to `Startup.DiscoverProviderAssemblies()`.
3. Implement `SearchProviderManager` against existing `MerchelloDbContext.SearchProviderSettings` (with `IProviderSettingsProtector` for sensitive fields).
4. Implement `DatabaseSearchProvider` (SQLite-safe sorting/facets/suggestions) and `SearchResultFactory`.
5. Implement `IProductSearchService` / `ProductSearchService` and new search notifications.
6. Implement and register `SearchIndexNotificationHandler` (`ProductCreatedNotification`, `ProductSavedNotification`, `ProductDeletedNotification`).
7. Add `SearchApiController` and `SearchProvidersApiController`, register services in `Startup.cs`, and add unit/integration tests (SQLite + mock provider).
8. Add client methods in `merchello-api.ts` and backoffice Lit components in `Client/src/search/`.

## Related Docs

- [Architecture](../internal/architecture.md) · [Services & APIs](../internal/services-and-apis.md) · [Events, Jobs & Caching](../internal/events-jobs-caching.md) · [Backoffice UI](../internal/backoffice-ui.md) · [EF Core & Migrations](../internal/ef-core-and-migrations.md)
- [Planned Features](../documentation/planned/planned-features.md) · [Product Filters](../documentation/products/product-filters.md) · [Notification System](../documentation/notifications/notification-system.md) · [Storefront Context](../documentation/storefront/storefront-context.md)
