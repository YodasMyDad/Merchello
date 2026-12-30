using System.Diagnostics;
using Merchello.Core.Data;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Core.Search;
using Umbraco.Cms.Core.Search.Indexing;
using Umbraco.Cms.Core.Search.Querying.Faceting;
using Umbraco.Cms.Core.Search.Querying.Filtering;
using Umbraco.Cms.Core.Search.Querying.Sorting;
using MerchelloSearchResult = Merchello.Core.Search.Models.SearchResult;
using UmbracoSearchResult = Umbraco.Cms.Core.Search.Querying.SearchResult;

namespace Merchello.Search;

/// <summary>
/// Pluggable Merchello <c>ISearchProvider</c> backed by Umbraco's <c>Umbraco.Cms.Search.Core</c>
/// <see cref="IIndexer"/> and <see cref="ISearcher"/> abstractions (supporting Examine, Elasticsearch,
/// Typesense, Algolia, and <c>Umbraco.AI.Search</c> interchangeably).
/// </summary>
public class UmbracoSearchProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<UmbracoSearchProvider>? logger = null,
    MerchelloProductIndexDocumentBuilder? documentBuilder = null,
    IOptions<MerchelloSearchOptions>? options = null,
    IIndexerResolver? indexerResolver = null,
    ISearcherResolver? searcherResolver = null,
    IIndexer? fallbackIndexer = null,
    ISearcher? fallbackSearcher = null,
    IMerchelloMultiStoreService? multiStoreService = null) : SearchProviderBase
{
    private const int RebuildBatchSize = 250;
    /// <summary>
    /// Upper bound on index candidates fetched for per-store / per-collection custom metric sorting
    /// (Featured, BestSelling, Rating in multi-store mode) to balance catalog coverage with bounded memory/DB load.
    /// </summary>
    private const int MaxCustomMetricSortCandidates = 10_000;
    private const int MaxPostFilterRefillPasses = 3;
    private const int MaxSearchQueryLength = 256;
    private const decimal InclusiveUpperBoundEpsilon = 0.0001m;

    private readonly ILogger<UmbracoSearchProvider> _logger = logger ?? NullLogger<UmbracoSearchProvider>.Instance;
    private readonly MerchelloProductIndexDocumentBuilder _documentBuilder = documentBuilder ?? new MerchelloProductIndexDocumentBuilder();

    public override SearchProviderMetadata Metadata => new(
        Key: MerchelloSearchConstants.ProviderKey,
        DisplayName: "Umbraco Search",
        Description: "Indexes and queries products via Umbraco's pluggable Umbraco.Cms.Search.Core abstractions (Examine, Elasticsearch, Typesense, Algolia, or Umbraco.AI.Search).",
        Icon: "icon-search",
        SupportsFacets: true,
        SupportsSuggestions: true,
        SupportsIncrementalIndexing: true);

    public override IReadOnlyList<SearchProviderConfigFieldDto> GetConfigurationFields() =>
    [
        new SearchProviderConfigFieldDto
        {
            Key = MerchelloSearchConstants.IndexAliasSettingKey,
            Label = "Index Alias",
            Description = "Umbraco Search index alias registered with IndexOptions (default: Merchello_Products).",
            FieldType = "text",
            IsRequired = false,
            IsSensitive = false,
            DefaultValue = options?.Value.IndexAlias ?? MerchelloSearchConstants.DefaultIndexAlias
        }
    ];

    internal string ResolveIndexAlias()
    {
        if (Settings.TryGetValue(MerchelloSearchConstants.IndexAliasSettingKey, out var configured) &&
            !string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        if (!string.IsNullOrWhiteSpace(options?.Value.IndexAlias))
        {
            return options.Value.IndexAlias.Trim();
        }

        return MerchelloSearchConstants.DefaultIndexAlias;
    }

    public override async Task<MerchelloSearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var sw = Stopwatch.StartNew();
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var indexAlias = ResolveIndexAlias();

        var searcher = TryResolveSearcher(indexAlias);
        if (searcher == null)
        {
            _logger.LogWarning(
                "Umbraco Search provider is active for index '{IndexAlias}' but no ISearcher is registered. Call builder.AddSearchCore() and a search provider (e.g. builder.AddExamineSearchProvider()).",
                indexAlias);

            return new MerchelloSearchResult
            {
                ProviderKey = Metadata.Key,
                Page = page,
                PageSize = pageSize,
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        // Resolve multi-store scoping BEFORE opening any DB scope.
        HashSet<Guid>? allowedProductRootIds = null;
        HashSet<Guid>? allowedWarehouseIds = null;
        var restrictToStoreId = (Guid?)null;
        var isMultiStoreActive = false;
        if (query.StoreId.HasValue && query.StoreId.Value != Guid.Empty && multiStoreService != null)
        {
            allowedProductRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(query.StoreId.Value, ct);
            allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(query.StoreId.Value, ct);
            if (allowedProductRootIds != null)
            {
                restrictToStoreId = query.StoreId.Value;
            }
        }

        if (allowedProductRootIds is { Count: 0 })
        {
            return new MerchelloSearchResult
            {
                ProviderKey = Metadata.Key,
                Page = page,
                PageSize = pageSize,
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        var filters = BuildFilters(query, restrictToStoreId, allowedWarehouseIds);
        var facets = query.IncludeFacets ? BuildFacets() : null;
        var trimmedQuery = NormalizeSearchText(query.Query);
        var hasTextQuery = !string.IsNullOrEmpty(trimmedQuery);
        var normalizedSort = SearchSortOptions.Normalize(
            query.SortBy,
            hasTextQuery ? SearchSortOptions.Relevance : SearchSortOptions.NameAsc);
        var sorters = BuildSorters(normalizedSort, hasTextQuery);

        var isCollectionFeaturedSort =
            normalizedSort == SearchSortOptions.Featured &&
            query.CollectionIds is { Count: > 0 };

        if (query.StoreId.HasValue &&
            query.StoreId.Value != Guid.Empty &&
            multiStoreService != null &&
            normalizedSort is SearchSortOptions.BestSelling or SearchSortOptions.Rating)
        {
            isMultiStoreActive = await multiStoreService.GetActiveStoreCountAsync(ct) > 1;
        }

        var requiresCustomMetricOrdering = isCollectionFeaturedSort || isMultiStoreActive;

        List<SearchHit> hits;
        List<SearchFacetGroup> mappedFacets;
        int totalCount;

        if (!requiresCustomMetricOrdering)
        {
            var skip = PagingHelper.GetSearchSkip(page, pageSize);
            // Always query with culture: null against the single invariant document per ProductRoot
            // so providers like Examine never match invariant + localized duplicates (2x hits/totals/facets).
            var umbracoResult = await ExecuteSearchWithFacetFallbackAsync(
                searcher,
                indexAlias,
                trimmedQuery,
                filters.Count > 0 ? filters : null,
                facets,
                sorters,
                skip,
                pageSize,
                ct);

            totalCount = (int)Math.Min(int.MaxValue, umbracoResult.Total);
            var rawDocIds = umbracoResult.Documents.Select(d => d.Id).Distinct().ToList();
            var seenDocIds = new HashSet<Guid>(rawDocIds);

            (hits, mappedFacets) = await HydrateResultsAsync(
                rawDocIds,
                umbracoResult.Facets,
                query,
                allowedProductRootIds,
                allowedWarehouseIds,
                ct);

            var staleFilteredCount = rawDocIds.Count - hits.Count;

            // If post-filtering (e.g. a product just crossed UnpublishAtUtc before index removal) under-filled
            // the page while more documents exist in the search index, re-fetch subsequent windows to backfill cleanly.
            if (staleFilteredCount > 0 && hits.Count < pageSize && rawDocIds.Count >= pageSize)
            {
                var nextSkip = skip + pageSize;
                for (var pass = 0; pass < MaxPostFilterRefillPasses && hits.Count < pageSize && nextSkip < totalCount; pass++)
                {
                    var refillResult = await ExecuteSearchWithFacetFallbackAsync(
                        searcher,
                        indexAlias,
                        trimmedQuery,
                        filters.Count > 0 ? filters : null,
                        facets: null,
                        sorters,
                        nextSkip,
                        pageSize,
                        ct);

                    var refillDocs = refillResult.Documents.ToList();
                    var nextBatchIds = refillDocs
                        .Select(d => d.Id)
                        .Where(seenDocIds.Add)
                        .ToList();

                    if (nextBatchIds.Count == 0)
                    {
                        break;
                    }

                    var (refillHits, _) = await HydrateResultsAsync(
                        nextBatchIds,
                        [],
                        query,
                        allowedProductRootIds,
                        allowedWarehouseIds,
                        ct);

                    staleFilteredCount += nextBatchIds.Count - refillHits.Count;
                    var needed = pageSize - hits.Count;
                    hits.AddRange(refillHits.Take(needed));

                    if (refillDocs.Count < pageSize)
                    {
                        break;
                    }

                    nextSkip += pageSize;
                }
            }

            if (staleFilteredCount > 0)
            {
                totalCount = Math.Max(hits.Count, totalCount - staleFilteredCount);
            }
        }
        else
        {
            var (orderedDocIds, scopedTotal, rawFacets) = await SearchWithScopedMetricOrderingAsync(
                searcher,
                indexAlias,
                trimmedQuery,
                filters,
                facets,
                sorters,
                normalizedSort,
                query.StoreId,
                allowedProductRootIds,
                primaryCollectionId: query.CollectionIds is { Count: > 0 } ? query.CollectionIds[0] : null,
                page,
                pageSize,
                ct);

            totalCount = scopedTotal;
            (hits, mappedFacets) = await HydrateResultsAsync(
                orderedDocIds,
                rawFacets,
                query,
                allowedProductRootIds,
                allowedWarehouseIds,
                ct);
        }

        sw.Stop();
        return new MerchelloSearchResult
        {
            ProviderKey = Metadata.Key,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            DurationMs = sw.ElapsedMilliseconds,
            Hits = hits,
            Facets = mappedFacets
        };
    }

    public override async Task<IReadOnlyList<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        Guid? storeId = null,
        string? culture = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return [];
        }

        var indexAlias = ResolveIndexAlias();
        var searcher = TryResolveSearcher(indexAlias);
        if (searcher == null)
        {
            return [];
        }

        var limit = Math.Clamp(maxResults, 1, 25);
        HashSet<Guid>? allowedProductRootIds = null;
        var restrictToStoreId = (Guid?)null;
        if (storeId.HasValue && storeId.Value != Guid.Empty && multiStoreService != null)
        {
            allowedProductRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeId.Value, ct);
            if (allowedProductRootIds is { Count: 0 })
            {
                return [];
            }

            if (allowedProductRootIds != null)
            {
                restrictToStoreId = storeId.Value;
            }
        }

        List<Filter>? filters = null;
        if (restrictToStoreId.HasValue)
        {
            filters =
            [
                new KeywordFilter(
                    MerchelloSearchFieldNames.StoreIds,
                    [restrictToStoreId.Value.ToString("D")],
                    Negate: false)
            ];
        }

        var trimmedPrefix = NormalizeSearchText(prefix);
        if (string.IsNullOrEmpty(trimmedPrefix))
        {
            return [];
        }
        var normalizedCulture = string.IsNullOrWhiteSpace(culture) ? null : culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];

        var candidateTake = Math.Min(limit * 2, 50);
        var umbracoResult = await searcher.SearchAsync(
            indexAlias,
            query: trimmedPrefix,
            filters: filters,
            facets: null,
            sorters: [new ScoreSorter(Direction.Descending)],
            culture: null,
            segment: null,
            accessContext: null,
            skip: 0,
            take: candidateTake,
            maxSuggestions: restrictToStoreId.HasValue ? 0 : limit,
            cancellationToken: ct);

        var suggestions = new List<string>(limit);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Only consume global provider-level suggestions when the store catalog is unrestricted
        if (!restrictToStoreId.HasValue && umbracoResult.Suggestions != null)
        {
            foreach (var suggestion in umbracoResult.Suggestions)
            {
                if (!string.IsNullOrWhiteSpace(suggestion) && seen.Add(suggestion.Trim()))
                {
                    suggestions.Add(suggestion.Trim());
                    if (suggestions.Count >= limit)
                    {
                        return suggestions;
                    }
                }
            }
        }

        var docIds = umbracoResult.Documents
            .Select(d => d.Id)
            .Distinct()
            .Where(id => allowedProductRootIds == null || allowedProductRootIds.Contains(id))
            .ToList();

        if (docIds.Count > 0)
        {
            var utcNow = DateTime.UtcNow;
            using var scope = efCoreScopeProvider.CreateScope();
            var namesById = await scope.ExecuteWithContextAsync(async db =>
            {
                var roots = await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => docIds.Contains(pr.Id) &&
                                 !pr.NoIndex &&
                                 pr.Status == ProductStatus.Active &&
                                 (pr.PublishAtUtc == null || pr.PublishAtUtc <= utcNow) &&
                                 (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > utcNow))
                    .Select(pr => new { pr.Id, pr.RootName })
                    .ToDictionaryAsync(x => x.Id, x => x.RootName, ct);

                if (normalizedCulture != null)
                {
                    var neutral = neutralCulture!;
                    var neutralPrefix = neutral + "-";
                    var translations = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => docIds.Contains(t.ProductRootId) &&
                                    t.RootName != null &&
                                    (t.Culture == normalizedCulture ||
                                     t.Culture == neutral ||
                                     t.Culture.StartsWith(neutralPrefix)))
                        .Select(t => new { t.ProductRootId, t.Culture, t.RootName })
                        .ToListAsync(ct);

                    foreach (var group in translations.GroupBy(t => t.ProductRootId))
                    {
                        var chosen = group.FirstOrDefault(t =>
                                string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                            ?? group.FirstOrDefault(t =>
                                string.Equals(t.Culture, neutral, StringComparison.OrdinalIgnoreCase))
                            ?? group.First();
                        if (!string.IsNullOrWhiteSpace(chosen.RootName))
                        {
                            roots[group.Key] = chosen.RootName;
                        }
                    }
                }

                return roots;
            });
            scope.Complete();

            foreach (var id in docIds)
            {
                if (namesById.TryGetValue(id, out var name) &&
                    !string.IsNullOrWhiteSpace(name) &&
                    seen.Add(name.Trim()))
                {
                    suggestions.Add(name.Trim());
                    if (suggestions.Count >= limit)
                    {
                        break;
                    }
                }
            }
        }

        return suggestions;
    }

    public override async Task IndexProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        var indexAlias = ResolveIndexAlias();
        var indexer = TryResolveIndexer(indexAlias);
        if (indexer == null)
        {
            _logger.LogDebug("Skipping IndexProductAsync for {ProductRootId}: no IIndexer registered for '{IndexAlias}'.", productRootId, indexAlias);
            return;
        }

        var utcNow = DateTime.UtcNow;
        ProductRoot? root;
        List<Core.Localization.Models.ProductRootTranslation> translations = [];
        List<Guid> assignedStoreIds = [];
        Dictionary<Guid, HashSet<Guid>> explodedBundles = [];
        Dictionary<Guid, int> salesCounts = [];
        Dictionary<Guid, SearchProductMetricsHelper.RatingSummary> ratings = [];
        Dictionary<Guid, int> featuredOrders = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            root = await scope.ExecuteWithContextAsync(async db =>
            {
                var loaded = await db.RootProducts
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootCollections)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.ProductRootTags)
                        .ThenInclude(rt => rt.ProductTag)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.Filters)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .FirstOrDefaultAsync(pr => pr.Id == productRootId, ct);

                if (loaded == null || loaded.NoIndex || !loaded.IsCurrentlyPublished(utcNow) || loaded.Products.Count == 0)
                {
                    return null;
                }

                translations = await db.ProductRootTranslations
                    .AsNoTracking()
                    .Where(t => t.ProductRootId == productRootId)
                    .ToListAsync(ct);

                assignedStoreIds = await db.MerchelloStoreProducts
                    .AsNoTracking()
                    .Where(sp => sp.ProductRootId == productRootId)
                    .Select(sp => sp.StoreId)
                    .Distinct()
                    .ToListAsync(ct);

                var explodedBundleIds = loaded.Products
                    .Where(p => p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                    .Select(p => p.Id)
                    .ToList();

                explodedBundles = explodedBundleIds.Count > 0
                    ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(db, explodedBundleIds, ct)
                    : [];

                Guid[] singleRoot = [productRootId];
                salesCounts = await SearchProductMetricsHelper.LoadSalesQuantityByRootAsync(db, singleRoot, storeId: null, ct);
                ratings = await SearchProductMetricsHelper.LoadApprovedRatingsByRootAsync(db, singleRoot, storeId: null, ct);
                featuredOrders = await SearchProductMetricsHelper.LoadFeaturedSortOrderByRootAsync(db, singleRoot, collectionId: null, ct);

                return loaded;
            });
            scope.Complete();
        }

        if (root == null)
        {
            await indexer.DeleteAsync(indexAlias, [productRootId], ct);
            UmbracoSearchIndexState.RecordUpdate(indexAlias, DateTime.UtcNow);
            return;
        }

        var sales = salesCounts.GetValueOrDefault(root.Id);
        double? avgRating = ratings.TryGetValue(root.Id, out var r) ? r.AverageRating : null;
        var reviewCount = ratings.TryGetValue(root.Id, out var rc) ? rc.ReviewCount : 0;
        var featuredOrder = featuredOrders.GetValueOrDefault(root.Id, int.MaxValue);

        var (variations, fields) = _documentBuilder.Build(
            root,
            translations,
            explodedBundles,
            sales,
            avgRating,
            reviewCount,
            featuredOrder,
            assignedStoreIds);

        await indexer.AddOrUpdateAsync(
            indexAlias,
            root.Id,
            UmbracoObjectTypes.Unknown,
            variations,
            fields,
            protection: null,
            ct);

        UmbracoSearchIndexState.RecordUpdate(indexAlias, DateTime.UtcNow);
    }

    public override async Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        var indexAlias = ResolveIndexAlias();
        var indexer = TryResolveIndexer(indexAlias);
        if (indexer == null)
        {
            return;
        }

        await indexer.DeleteAsync(indexAlias, [productRootId], ct);
        UmbracoSearchIndexState.RecordUpdate(indexAlias, DateTime.UtcNow);
    }

    public override async Task RebuildIndexAsync(CancellationToken ct = default)
    {
        var indexAlias = ResolveIndexAlias();
        var indexer = TryResolveIndexer(indexAlias);
        if (indexer == null)
        {
            _logger.LogWarning("Cannot rebuild Umbraco Search index '{IndexAlias}': no IIndexer is registered.", indexAlias);
            return;
        }

        await RebuildIndexWithIndexerAsync(indexer, indexAlias, ct);
    }

    internal async Task RebuildIndexWithIndexerAsync(IIndexer indexer, string indexAlias, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(indexer);

        await indexer.ResetAsync(indexAlias, ct);

        var utcNow = DateTime.UtcNow;
        List<Guid> publishedRootIds;
        Dictionary<Guid, HashSet<Guid>> explodedBundles;
        Dictionary<Guid, int> salesCounts;
        Dictionary<Guid, SearchProductMetricsHelper.RatingSummary> ratings;
        Dictionary<Guid, int> featuredOrders;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (publishedRootIds, explodedBundles, salesCounts, ratings, featuredOrders) = await scope.ExecuteWithContextAsync(async db =>
            {
                var ids = await db.RootProducts
                    .AsNoTracking()
                    .Where(pr =>
                        !pr.NoIndex &&
                        pr.Status == ProductStatus.Active &&
                        (pr.PublishAtUtc == null || pr.PublishAtUtc <= utcNow) &&
                        (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > utcNow) &&
                        pr.Products.Any())
                    .Select(pr => pr.Id)
                    .ToListAsync(ct);

                var bundles = await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(db, targetBundleProductIds: null, ct);
                var sales = await SearchProductMetricsHelper.LoadSalesQuantityByRootAsync(db, ids, storeId: null, ct);
                var approvedRatings = await SearchProductMetricsHelper.LoadApprovedRatingsByRootAsync(db, ids, storeId: null, ct);
                var featured = await SearchProductMetricsHelper.LoadFeaturedSortOrderByRootAsync(db, ids, collectionId: null, ct);

                return (ids, bundles, sales, approvedRatings, featured);
            });
            scope.Complete();
        }

        foreach (var batch in publishedRootIds.Chunk(RebuildBatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var batchIds = batch.ToList();

            List<ProductRoot> roots;
            Dictionary<Guid, List<Core.Localization.Models.ProductRootTranslation>> translationsByRoot;
            Dictionary<Guid, List<Guid>> storeIdsByRoot;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (roots, translationsByRoot, storeIdsByRoot) = await scope.ExecuteWithContextAsync(async db =>
                {
                    var loadedRoots = await db.RootProducts
                        .AsNoTracking()
                        .AsSplitQuery()
                        .Include(pr => pr.ProductType)
                        .Include(pr => pr.Collections)
                        .Include(pr => pr.ProductRootCollections)
                        .Include(pr => pr.ProductRootWarehouses)
                        .Include(pr => pr.ProductRootTags)
                            .ThenInclude(rt => rt.ProductTag)
                        .Include(pr => pr.Products)
                            .ThenInclude(p => p.Filters)
                        .Include(pr => pr.Products)
                            .ThenInclude(p => p.ProductWarehouses)
                        .Where(pr => batchIds.Contains(pr.Id))
                        .ToListAsync(ct);

                    var translations = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => batchIds.Contains(t.ProductRootId))
                        .ToListAsync(ct);

                    var groupedTranslations = translations
                        .GroupBy(t => t.ProductRootId)
                        .ToDictionary(g => g.Key, g => g.ToList());

                    var storeAssignments = await db.MerchelloStoreProducts
                        .AsNoTracking()
                        .Where(sp => batchIds.Contains(sp.ProductRootId))
                        .Select(sp => new { sp.ProductRootId, sp.StoreId })
                        .ToListAsync(ct);

                    var groupedStores = storeAssignments
                        .GroupBy(x => x.ProductRootId)
                        .ToDictionary(g => g.Key, g => g.Select(x => x.StoreId).Distinct().ToList());

                    return (loadedRoots, groupedTranslations, groupedStores);
                });
                scope.Complete();
            }

            foreach (var root in roots)
            {
                ct.ThrowIfCancellationRequested();
                if (root.Products.Count == 0)
                {
                    continue;
                }

                translationsByRoot.TryGetValue(root.Id, out var rootTranslations);
                storeIdsByRoot.TryGetValue(root.Id, out var assignedStoreIds);
                var sales = salesCounts.GetValueOrDefault(root.Id);
                double? avgRating = ratings.TryGetValue(root.Id, out var r) ? r.AverageRating : null;
                var reviewCount = ratings.TryGetValue(root.Id, out var rc) ? rc.ReviewCount : 0;
                var featuredOrder = featuredOrders.GetValueOrDefault(root.Id, int.MaxValue);

                var (variations, fields) = _documentBuilder.Build(
                    root,
                    rootTranslations,
                    explodedBundles,
                    sales,
                    avgRating,
                    reviewCount,
                    featuredOrder,
                    assignedStoreIds);

                await indexer.AddOrUpdateAsync(
                    indexAlias,
                    root.Id,
                    UmbracoObjectTypes.Unknown,
                    variations,
                    fields,
                    protection: null,
                    ct);
            }
        }

        UmbracoSearchIndexState.RecordRebuild(indexAlias, DateTime.UtcNow);
    }

    public override async Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default)
    {
        var indexAlias = ResolveIndexAlias();
        var (lastRebuiltUtc, lastUpdatedUtc) = UmbracoSearchIndexState.Get(indexAlias);
        var indexer = TryResolveIndexer(indexAlias);
        if (indexer == null)
        {
            return new SearchIndexStats
            {
                ProviderKey = Metadata.Key,
                IndexedDocumentCount = 0,
                LastRebuiltUtc = lastRebuiltUtc,
                LastUpdatedUtc = lastUpdatedUtc,
                IsHealthy = false,
                StatusMessage = $"Umbraco Search is not configured for index '{indexAlias}'. Call builder.AddSearchCore() and register a search provider (e.g., builder.AddExamineSearchProvider()) in Program.cs."
            };
        }

        try
        {
            var metadata = await indexer.GetMetadataAsync(indexAlias, ct);
            var isHealthy = metadata.HealthStatus is HealthStatus.Healthy or HealthStatus.Empty or HealthStatus.Rebuilding;
            var providerLabel = string.IsNullOrWhiteSpace(metadata.ProviderName) ? "Umbraco Search" : metadata.ProviderName;
            return new SearchIndexStats
            {
                ProviderKey = Metadata.Key,
                IndexedDocumentCount = (int)Math.Min(int.MaxValue, metadata.DocumentCount),
                LastRebuiltUtc = lastRebuiltUtc,
                LastUpdatedUtc = lastUpdatedUtc,
                IsHealthy = isHealthy,
                StatusMessage = $"{providerLabel} ({indexAlias}) — {metadata.HealthStatus}"
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to retrieve Umbraco Search metadata for index '{IndexAlias}'.", indexAlias);
            return new SearchIndexStats
            {
                ProviderKey = Metadata.Key,
                IndexedDocumentCount = 0,
                LastRebuiltUtc = lastRebuiltUtc,
                LastUpdatedUtc = lastUpdatedUtc,
                IsHealthy = false,
                StatusMessage = $"Unable to query index '{indexAlias}': {ex.Message}"
            };
        }
    }

    private IIndexer? TryResolveIndexer(string indexAlias)
    {
        if (indexerResolver != null)
        {
            try
            {
                var resolved = indexerResolver.GetIndexer(indexAlias);
                if (resolved != null)
                {
                    return resolved;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "IIndexerResolver could not resolve index '{IndexAlias}'; falling back to default IIndexer.", indexAlias);
            }
        }

        return fallbackIndexer;
    }

    private ISearcher? TryResolveSearcher(string indexAlias)
    {
        if (searcherResolver != null)
        {
            try
            {
                var resolved = searcherResolver.GetSearcher(indexAlias);
                if (resolved != null)
                {
                    return resolved;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ISearcherResolver could not resolve index '{IndexAlias}'; falling back to default ISearcher.", indexAlias);
            }
        }

        return fallbackSearcher;
    }

    private static List<Filter> BuildFilters(
        SearchQuery query,
        Guid? restrictToStoreId,
        HashSet<Guid>? allowedWarehouseIds)
    {
        var filters = new List<Filter>();

        if (restrictToStoreId.HasValue && restrictToStoreId.Value != Guid.Empty)
        {
            filters.Add(new KeywordFilter(
                MerchelloSearchFieldNames.StoreIds,
                [restrictToStoreId.Value.ToString("D")],
                Negate: false));
        }

        if (query.CollectionIds is { Count: > 0 })
        {
            filters.Add(new KeywordFilter(
                MerchelloSearchFieldNames.CollectionIds,
                query.CollectionIds.Select(id => id.ToString("D")).Distinct().ToArray(),
                Negate: false));
        }

        if (query.ProductTypeIds is { Count: > 0 })
        {
            filters.Add(new KeywordFilter(
                MerchelloSearchFieldNames.ProductTypeId,
                query.ProductTypeIds.Select(id => id.ToString("D")).Distinct().ToArray(),
                Negate: false));
        }

        if (query.FilterIds is { Count: > 0 })
        {
            filters.Add(new KeywordFilter(
                MerchelloSearchFieldNames.FilterIds,
                query.FilterIds.Select(id => id.ToString("D")).Distinct().ToArray(),
                Negate: false));
        }

        if (query.MinPrice.HasValue)
        {
            // Product range [minPrice, maxPrice] overlaps [query.MinPrice, ∞) when maxPrice >= query.MinPrice
            filters.Add(DecimalRangeFilter.Single(
                MerchelloSearchFieldNames.MaxPrice,
                query.MinPrice.Value,
                maximumValue: null,
                negate: false));
        }

        if (query.MaxPrice.HasValue)
        {
            // Umbraco Search DecimalRangeFilter upper bound is exclusive: add epsilon to include exact MaxPrice.
            filters.Add(DecimalRangeFilter.Single(
                MerchelloSearchFieldNames.MinPrice,
                minimumValue: null,
                query.MaxPrice.Value + InclusiveUpperBoundEpsilon,
                negate: false));
        }

        if (query.InStockOnly == true)
        {
            if (allowedWarehouseIds != null)
            {
                var warehouseValues = allowedWarehouseIds
                    .Select(id => id.ToString("D"))
                    .Append(MerchelloSearchConstants.DigitalSentinel)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                filters.Add(new KeywordFilter(
                    MerchelloSearchFieldNames.InStockWarehouses,
                    warehouseValues,
                    Negate: false));
            }
            else
            {
                filters.Add(new KeywordFilter(
                    MerchelloSearchFieldNames.InStockWarehouses,
                    [MerchelloSearchConstants.InStockAnySentinel],
                    Negate: false));
            }
        }

        return filters;
    }

    private static List<Facet> BuildFacets() =>
    [
        new KeywordFacet(MerchelloSearchFieldNames.ProductTypeId),
        new KeywordFacet(MerchelloSearchFieldNames.CollectionIds),
        new KeywordFacet(MerchelloSearchFieldNames.FilterIds)
    ];

    private static List<Sorter> BuildSorters(string normalizedSort, bool hasTextQuery)
    {
        return normalizedSort switch
        {
            SearchSortOptions.PriceAsc =>
                [new DecimalSorter(MerchelloSearchFieldNames.MinPrice, Direction.Ascending), new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)],
            SearchSortOptions.PriceDesc =>
                [new DecimalSorter(MerchelloSearchFieldNames.MinPrice, Direction.Descending), new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)],
            SearchSortOptions.NameAsc =>
                [new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)],
            SearchSortOptions.NameDesc =>
                [new TextSorter(MerchelloSearchFieldNames.Name, Direction.Descending)],
            SearchSortOptions.BestSelling =>
                [new IntegerSorter(MerchelloSearchFieldNames.SalesCount, Direction.Descending), new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)],
            SearchSortOptions.Newest =>
                [new DateTimeOffsetSorter(MerchelloSearchFieldNames.DateCreated, Direction.Descending), new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)],
            SearchSortOptions.Oldest =>
                [new DateTimeOffsetSorter(MerchelloSearchFieldNames.DateCreated, Direction.Ascending), new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)],
            SearchSortOptions.Featured =>
                [new IntegerSorter(MerchelloSearchFieldNames.FeaturedOrder, Direction.Ascending), new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)],
            SearchSortOptions.Rating =>
                [
                    new DecimalSorter(MerchelloSearchFieldNames.AverageRating, Direction.Descending),
                    new IntegerSorter(MerchelloSearchFieldNames.ReviewCount, Direction.Descending),
                    new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)
                ],
            _ => hasTextQuery
                ? [new ScoreSorter(Direction.Descending), new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)]
                : [new TextSorter(MerchelloSearchFieldNames.Name, Direction.Ascending)]
        };
    }

    private async Task<UmbracoSearchResult> ExecuteSearchWithFacetFallbackAsync(
        ISearcher searcher,
        string indexAlias,
        string? query,
        List<Filter>? filters,
        List<Facet>? facets,
        List<Sorter> sorters,
        int skip,
        int take,
        CancellationToken ct)
    {
        try
        {
            return await searcher.SearchAsync(
                indexAlias,
                query: query,
                filters: filters,
                facets: facets,
                sorters: sorters,
                culture: null,
                segment: null,
                accessContext: null,
                skip: skip,
                take: take,
                maxSuggestions: 0,
                cancellationToken: ct);
        }
        catch (Exception ex) when (facets is { Count: > 0 } && IsMissingFacetIndexException(ex))
        {
            _logger.LogDebug(
                ex,
                "Umbraco Search index '{IndexAlias}' has no initialized facet dimensions yet (e.g., empty index); retrying query without facets.",
                indexAlias);

            return await searcher.SearchAsync(
                indexAlias,
                query: query,
                filters: filters,
                facets: null,
                sorters: sorters,
                culture: null,
                segment: null,
                accessContext: null,
                skip: skip,
                take: take,
                maxSuggestions: 0,
                cancellationToken: ct);
        }
    }

    private static bool IsMissingFacetIndexException(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is ArgumentException argEx &&
                (argEx.Message.Contains("$facets", StringComparison.OrdinalIgnoreCase) ||
                 argEx.Message.Contains("was not indexed", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (string.Equals(current.GetType().Name, "ConfigurationException", StringComparison.Ordinal) &&
                current.Message.Contains("facet", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<(List<Guid> PageIds, int TotalCount, IEnumerable<FacetResult> Facets)> SearchWithScopedMetricOrderingAsync(
        ISearcher searcher,
        string indexAlias,
        string? query,
        List<Filter> filters,
        List<Facet>? facets,
        List<Sorter> sorters,
        string normalizedSort,
        Guid? storeId,
        HashSet<Guid>? allowedProductRootIds,
        Guid? primaryCollectionId,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        UmbracoSearchResult initial = await ExecuteSearchWithFacetFallbackAsync(
            searcher,
            indexAlias,
            query,
            filters.Count > 0 ? filters : null,
            facets,
            sorters,
            skip: 0,
            take: MaxCustomMetricSortCandidates,
            ct);

        var totalCount = (int)Math.Min(int.MaxValue, initial.Total);
        var rawCandidateIds = initial.Documents.Select(d => d.Id).Distinct().ToList();
        var candidateIds = allowedProductRootIds != null
            ? rawCandidateIds.Where(allowedProductRootIds.Contains).ToList()
            : rawCandidateIds;
        var unauthorizedCount = rawCandidateIds.Count - candidateIds.Count;
        if (candidateIds.Count == 0)
        {
            return ([], 0, initial.Facets);
        }

        var utcNow = DateTime.UtcNow;
        var rankIndex = candidateIds
            .Select((id, index) => (id, index))
            .ToDictionary(x => x.id, x => x.index);

        List<Guid> ordered;
        var staleRemovedCount = 0;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (ordered, staleRemovedCount) = await scope.ExecuteWithContextAsync(async db =>
            {
                // Filter out any stale indexed documents that are no longer published or have NoIndex set
                var publishedIdSet = new HashSet<Guid>();
                foreach (var chunk in candidateIds.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    var liveIds = await db.RootProducts
                        .AsNoTracking()
                        .Where(pr => chunkIds.Contains(pr.Id) &&
                                     !pr.NoIndex &&
                                     pr.Status == ProductStatus.Active &&
                                     (pr.PublishAtUtc == null || pr.PublishAtUtc <= utcNow) &&
                                     (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > utcNow) &&
                                     pr.Products.Any())
                        .Select(pr => pr.Id)
                        .ToListAsync(ct);
                    publishedIdSet.UnionWith(liveIds);
                }

                var validIds = candidateIds.Where(publishedIdSet.Contains).ToList();
                var removedCount = candidateIds.Count - validIds.Count;
                if (validIds.Count <= 1)
                {
                    return (validIds, removedCount);
                }

                if (normalizedSort == SearchSortOptions.Featured && primaryCollectionId.HasValue)
                {
                    var featuredOrders = await SearchProductMetricsHelper.LoadFeaturedSortOrderByRootAsync(
                        db, validIds, primaryCollectionId, ct);
                    return (validIds
                        .OrderBy(id => featuredOrders.GetValueOrDefault(id, int.MaxValue))
                        .ThenBy(id => rankIndex[id])
                        .ToList(), removedCount);
                }

                if (normalizedSort == SearchSortOptions.BestSelling)
                {
                    var sales = await SearchProductMetricsHelper.LoadSalesQuantityByRootAsync(
                        db, validIds, storeId, ct);
                    return (validIds
                        .OrderByDescending(id => sales.GetValueOrDefault(id, 0))
                        .ThenBy(id => rankIndex[id])
                        .ToList(), removedCount);
                }

                if (normalizedSort == SearchSortOptions.Rating)
                {
                    var ratings = await SearchProductMetricsHelper.LoadApprovedRatingsByRootAsync(
                        db, validIds, storeId, ct);
                    return (validIds
                        .OrderByDescending(id => ratings.TryGetValue(id, out var r) ? r.AverageRating : 0d)
                        .ThenByDescending(id => ratings.TryGetValue(id, out var r) ? r.ReviewCount : 0)
                        .ThenBy(id => rankIndex[id])
                        .ToList(), removedCount);
                }

                return (validIds, removedCount);
            });
            scope.Complete();
        }

        var totalRemovedCount = staleRemovedCount + unauthorizedCount;
        if (totalRemovedCount > 0)
        {
            totalCount = Math.Max(ordered.Count, totalCount - totalRemovedCount);
        }

        var skip = PagingHelper.GetSkip(page, pageSize);
        var pageIds = ordered.Skip(skip).Take(pageSize).ToList();
        return (pageIds, totalCount, initial.Facets);
    }

    private async Task<(List<SearchHit> Hits, List<SearchFacetGroup> Facets)> HydrateResultsAsync(
        List<Guid> orderedDocIds,
        IEnumerable<FacetResult> rawFacets,
        SearchQuery query,
        HashSet<Guid>? allowedProductRootIds,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        var uniqueDocIds = orderedDocIds
            .Distinct()
            .Where(id => allowedProductRootIds == null || allowedProductRootIds.Contains(id))
            .ToList();
        var facetResults = rawFacets?.ToList() ?? [];
        if (uniqueDocIds.Count == 0 && facetResults.Count == 0)
        {
            return ([], []);
        }

        var utcNow = DateTime.UtcNow;
        var normalizedCulture = string.IsNullOrWhiteSpace(query.Culture) ? null : query.Culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];

        using var scope = efCoreScopeProvider.CreateScope();
        var (hits, facets) = await scope.ExecuteWithContextAsync(async db =>
        {
            var hydratedHits = new List<SearchHit>(uniqueDocIds.Count);
            if (uniqueDocIds.Count > 0)
            {
                var roots = await db.RootProducts
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .Where(pr => uniqueDocIds.Contains(pr.Id))
                    .ToListAsync(ct);

                var rootById = roots.ToDictionary(r => r.Id);

                Dictionary<Guid, (string? RootName, string? RootUrl)> translationsByRoot = [];
                if (normalizedCulture != null)
                {
                    var neutral = neutralCulture!;
                    var neutralPrefix = neutral + "-";
                    var translationRows = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => uniqueDocIds.Contains(t.ProductRootId) &&
                                    (t.Culture == normalizedCulture ||
                                     t.Culture == neutral ||
                                     t.Culture.StartsWith(neutralPrefix)))
                        .Select(t => new { t.ProductRootId, t.Culture, t.RootName, t.RootUrl })
                        .ToListAsync(ct);

                    foreach (var group in translationRows.GroupBy(t => t.ProductRootId))
                    {
                        var chosen = group.FirstOrDefault(t =>
                                string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                            ?? group.FirstOrDefault(t =>
                                string.Equals(t.Culture, neutral, StringComparison.OrdinalIgnoreCase))
                            ?? group.First();
                        translationsByRoot[group.Key] = (chosen.RootName, chosen.RootUrl);
                    }
                }

                var explodedBundleIds = roots
                    .SelectMany(r => r.Products)
                    .Where(p => p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                    .Select(p => p.Id)
                    .Distinct()
                    .ToList();

                var explodedBundles = explodedBundleIds.Count > 0
                    ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(db, explodedBundleIds, ct)
                    : [];

                var ratings = await SearchProductMetricsHelper.LoadApprovedRatingsByRootAsync(
                    db, uniqueDocIds, query.StoreId, ct);

                var position = 0;
                foreach (var id in uniqueDocIds)
                {
                    position++;
                    if (!rootById.TryGetValue(id, out var root) ||
                        root.NoIndex ||
                        !root.IsCurrentlyPublished(utcNow) ||
                        root.Products.Count == 0)
                    {
                        continue;
                    }

                    var prices = root.Products.Select(p => p.GetEffectiveSalePricing(utcNow).EffectivePrice).ToList();
                    var minPrice = prices.Count > 0 ? prices.Min() : 0m;
                    var maxPrice = prices.Count > 0 ? prices.Max() : 0m;
                    var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.FirstOrDefault();
                    var image = root.RootImages.FirstOrDefault() ?? defaultVariant?.Images.FirstOrDefault();
                    var inStock = SearchBundleAvailabilityHelper.IsRootInStock(root, allowedWarehouseIds, explodedBundles);
                    translationsByRoot.TryGetValue(root.Id, out var translation);
                    var displayName = !string.IsNullOrWhiteSpace(translation.RootName)
                        ? translation.RootName
                        : root.RootName ?? string.Empty;
                    var displayUrl = !string.IsNullOrWhiteSpace(translation.RootUrl)
                        ? translation.RootUrl
                        : root.RootUrl;

                    ratings.TryGetValue(root.Id, out var ratingInfo);

                    hydratedHits.Add(new SearchHit
                    {
                        ProductRootId = root.Id,
                        DefaultProductId = defaultVariant?.Id,
                        Name = displayName,
                        RootUrl = displayUrl,
                        Sku = defaultVariant?.Sku,
                        ImageUrl = image,
                        MinPrice = minPrice,
                        MaxPrice = maxPrice,
                        InStock = inStock,
                        Score = Math.Max(1d, uniqueDocIds.Count - position + 1d),
                        ProductTypeName = root.ProductType?.Name,
                        CollectionNames = root.Collections
                            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                            .Select(c => c.Name!)
                            .ToList(),
                        AverageRating = ratingInfo.ReviewCount > 0 ? ratingInfo.AverageRating : null,
                        ReviewCount = ratingInfo.ReviewCount
                    });
                }
            }

            var mappedFacets = query.IncludeFacets && facetResults.Count > 0
                ? await MapFacetsAsync(db, facetResults, ct)
                : [];

            return (hydratedHits, mappedFacets);
        });
        scope.Complete();

        return (hits, facets);
    }

    private static async Task<List<SearchFacetGroup>> MapFacetsAsync(
        MerchelloDbContext db,
        List<FacetResult> rawFacets,
        CancellationToken ct)
    {
        var groups = new List<SearchFacetGroup>();

        var typeBuckets = ExtractGuidFacetBuckets(rawFacets, MerchelloSearchFieldNames.ProductTypeId);
        if (typeBuckets.Count > 0)
        {
            var ids = typeBuckets.Keys.ToList();
            var names = await db.ProductTypes
                .AsNoTracking()
                .Where(pt => ids.Contains(pt.Id))
                .Select(pt => new { pt.Id, pt.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name ?? x.Id.ToString("D"), ct);

            var values = typeBuckets
                .Where(kvp => names.ContainsKey(kvp.Key))
                .Select(kvp => new SearchFacetValue
                {
                    Key = kvp.Key.ToString("D"),
                    Label = names[kvp.Key],
                    Count = kvp.Value
                })
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (values.Count > 0)
            {
                groups.Add(new SearchFacetGroup
                {
                    Key = "productType",
                    Label = "Product Type",
                    Values = values
                });
            }
        }

        var collectionBuckets = ExtractGuidFacetBuckets(rawFacets, MerchelloSearchFieldNames.CollectionIds);
        if (collectionBuckets.Count > 0)
        {
            var ids = collectionBuckets.Keys.ToList();
            var names = await db.ProductCollections
                .AsNoTracking()
                .Where(c => ids.Contains(c.Id))
                .Select(c => new { c.Id, c.Name })
                .ToDictionaryAsync(x => x.Id, x => x.Name ?? x.Id.ToString("D"), ct);

            var values = collectionBuckets
                .Where(kvp => names.ContainsKey(kvp.Key))
                .Select(kvp => new SearchFacetValue
                {
                    Key = kvp.Key.ToString("D"),
                    Label = names[kvp.Key],
                    Count = kvp.Value
                })
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (values.Count > 0)
            {
                groups.Add(new SearchFacetGroup
                {
                    Key = "collection",
                    Label = "Collections",
                    Values = values
                });
            }
        }

        var filterBuckets = ExtractGuidFacetBuckets(rawFacets, MerchelloSearchFieldNames.FilterIds);
        if (filterBuckets.Count > 0)
        {
            var ids = filterBuckets.Keys.ToList();
            var filterRows = await db.ProductFilters
                .AsNoTracking()
                .Include(f => f.ParentGroup)
                .Where(f => ids.Contains(f.Id))
                .Select(f => new
                {
                    f.Id,
                    f.Name,
                    GroupId = f.ProductFilterGroupId,
                    GroupName = f.ParentGroup != null ? f.ParentGroup.Name : "Filters"
                })
                .ToListAsync(ct);

            foreach (var grp in filterRows.GroupBy(f => new { f.GroupId, Name = f.GroupName ?? "Filters" }))
            {
                var values = grp
                    .Select(f => new SearchFacetValue
                    {
                        Key = f.Id.ToString("D"),
                        Label = f.Name ?? f.Id.ToString("D"),
                        Count = filterBuckets.GetValueOrDefault(f.Id)
                    })
                    .Where(v => v.Count > 0)
                    .OrderByDescending(v => v.Count)
                    .ThenBy(v => v.Label, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (values.Count > 0)
                {
                    groups.Add(new SearchFacetGroup
                    {
                        Key = $"filter:{grp.Key.GroupId:D}",
                        Label = grp.Key.Name,
                        Values = values
                    });
                }
            }
        }

        return groups;
    }

    private static Dictionary<Guid, int> ExtractGuidFacetBuckets(List<FacetResult> rawFacets, string fieldName)
    {
        var result = new Dictionary<Guid, int>();
        var facet = rawFacets.FirstOrDefault(f => string.Equals(f.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));
        if (facet == null)
        {
            return result;
        }

        foreach (var rawVal in facet.Values)
        {
            if (rawVal is KeywordFacetValue kv &&
                kv.Count > 0 &&
                Guid.TryParse(kv.Key, out var id))
            {
                result[id] = (int)Math.Min(int.MaxValue, kv.Count);
            }
        }

        return result;
    }

    private static string? NormalizeSearchText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var trimmed = input.Trim();
        return trimmed.Length > MaxSearchQueryLength
            ? trimmed[..MaxSearchQueryLength]
            : trimmed;
    }
}
