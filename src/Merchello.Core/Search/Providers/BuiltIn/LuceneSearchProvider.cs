using System.Diagnostics;
using Merchello.Core.Data;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Built-in high-speed tokenized BM25/TF-IDF inverted-index search provider (<c>lucene</c>) (P5.4 / Phase 13).
/// Supports live incremental product updates (<see cref="IndexProductAsync"/> / <see cref="RemoveProductAsync"/>),
/// full index rebuilds, stop-word stripping, plural/inflection stemming, bounded Damerau-Levenshtein fuzzy typo
/// tolerance, weighted field relevance scoring, merchandising sorts (<c>bestselling</c>, <c>newest</c>,
/// <c>featured</c>, <c>rating</c>), prefix autocomplete suggestions, and faceted counts.
/// </summary>
public partial class LuceneSearchProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloMultiStoreService? multiStoreService = null) : SearchProviderBase, IDisposable
{
    public const string ProviderKey = "lucene";
    private const int MaxPrefixExpandedTerms = 256;
    private const int MaxFuzzyExpandedTerms = 64;
    private const int MaxFuzzyQueryTokens = 6;
    private const int MaxFuzzyTokenLength = 32;

    private readonly ReaderWriterLockSlim _lock = new();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _pendingRebuildMutationsLock = new();
    private Dictionary<Guid, bool> _pendingRebuildMutations = [];
    private int _rebuildInProgress;
    private readonly Dictionary<Guid, IndexedProductDoc> _documents = [];
    private readonly Dictionary<string, HashSet<Guid>> _invertedIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<Guid>> _stemIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _sortedTerms = new(StringComparer.Ordinal);
    private Guid? _defaultStoreId;
    private bool _initialized;
    private int _disposed;
    private int _rebuildCount;
    private DateTime? _lastRebuiltUtc;
    private DateTime? _lastUpdatedUtc;

    internal int RebuildCount => Volatile.Read(ref _rebuildCount);
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public override SearchProviderMetadata Metadata { get; } = new(
        Key: ProviderKey,
        DisplayName: "Merchello Inverted Index (BM25 / Lucene-compatible)",
        Description: "High-speed tokenized BM25 inverted-index search with stemming, fuzzy typo tolerance, weighted fields, facets, prefix suggestions, and live incremental updates.",
        Icon: "icon-search",
        SupportsFacets: true,
        SupportsSuggestions: true,
        SupportsIncrementalIndexing: true);

    public override async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        await EnsureInitializedAsync(ct);

        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var rawQuery = query.Query?.Trim();
        var hasRawQuery = !string.IsNullOrWhiteSpace(rawQuery);
        var queryTokens = SearchTextAnalyzer.AnalyzeQuery(rawQuery, query.Culture);

        HashSet<Guid>? allowedProductIds = null;
        HashSet<Guid>? allowedWarehouseIds = null;
        if (multiStoreService != null && query.StoreId.HasValue && query.StoreId.Value != Guid.Empty)
        {
            var productTask = multiStoreService.GetAllowedProductRootIdsAsync(query.StoreId.Value, ct);
            allowedProductIds = productTask != null ? await productTask : null;

            var warehouseTask = multiStoreService.GetAllowedWarehouseIdsAsync(query.StoreId.Value, ct);
            allowedWarehouseIds = warehouseTask != null ? await warehouseTask : null;
        }

        // Non-empty query containing only punctuation/unindexable characters must return 0 hits, never the full catalog
        if (hasRawQuery && queryTokens.Count == 0)
        {
            sw.Stop();
            return new SearchResult
            {
                ProviderKey = ProviderKey,
                TotalCount = 0,
                Page = page,
                PageSize = pageSize,
                DurationMs = sw.ElapsedMilliseconds,
                Hits = [],
                Facets = []
            };
        }

        var nowUtc = DateTime.UtcNow;
        var normalizedCulture = NormalizeCulture(query.Culture);
        var normalizedSort = SearchSortOptions.Normalize(query.SortBy);
        var primaryCollectionId = query.CollectionIds is { Count: > 0 } ? query.CollectionIds[0] : (Guid?)null;
        var queryStoreId = query.StoreId.HasValue && query.StoreId.Value != Guid.Empty ? query.StoreId.Value : (Guid?)null;
        Guid? defaultStoreIdSnapshot;

        List<(IndexedProductDoc Doc, double Score)> matched = [];
        _lock.EnterReadLock();
        try
        {
            defaultStoreIdSnapshot = _defaultStoreId;
            IEnumerable<IndexedProductDoc> candidates;
            Dictionary<string, List<(string MatchedTerm, int EditDistance)>>? fuzzyTermsByQueryToken = null;

            if (queryTokens.Count == 0)
            {
                candidates = _documents.Values;
            }
            else
            {
                var candidateIds = SelectCandidatesUnlocked(queryTokens, includeFuzzyForAll: false, out fuzzyTermsByQueryToken);

                // If strict exact/stem/prefix intersection returned nothing, re-evaluate with bounded fuzzy expansion
                if (candidateIds.Count == 0 &&
                    queryTokens.Count <= MaxFuzzyQueryTokens &&
                    queryTokens.Any(t => t.MaxFuzzyDistance > 0 && t.Raw.Length <= MaxFuzzyTokenLength))
                {
                    candidateIds = SelectCandidatesUnlocked(queryTokens, includeFuzzyForAll: true, out fuzzyTermsByQueryToken);
                }

                candidates = candidateIds.Select(id => _documents[id]);
            }

            var docCount = Math.Max(1, _documents.Count);
            foreach (var doc in candidates)
            {
                if (!MatchesFilters(doc, query, allowedProductIds, allowedWarehouseIds, nowUtc))
                {
                    continue;
                }

                var score = queryTokens.Count == 0
                    ? 1.0
                    : ComputeBm25Score(doc, queryTokens, fuzzyTermsByQueryToken, docCount);

                if (score > 0)
                {
                    matched.Add((doc, score));
                }
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        var facets = query.IncludeFacets ? BuildFacets(matched) : [];

        var ordered = normalizedSort switch
        {
            SearchSortOptions.PriceAsc => matched
                .OrderBy(x => x.Doc.MinPrice)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.PriceDesc => matched
                .OrderByDescending(x => x.Doc.MinPrice)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.NameAsc => matched
                .OrderBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.NameDesc => matched
                .OrderByDescending(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.BestSelling => matched
                .OrderByDescending(x => ResolveSalesQuantity(x.Doc, queryStoreId, defaultStoreIdSnapshot))
                .ThenByDescending(x => x.Score)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.Newest => matched
                .OrderByDescending(x => x.Doc.DateCreatedUtc)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.Oldest => matched
                .OrderBy(x => x.Doc.DateCreatedUtc)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.Featured => matched
                .OrderBy(x => ResolveFeaturedSortOrder(x.Doc, primaryCollectionId))
                .ThenByDescending(x => x.Score)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            SearchSortOptions.Rating => matched
                .OrderByDescending(x => ResolveRating(x.Doc, queryStoreId, defaultStoreIdSnapshot).AverageRating)
                .ThenByDescending(x => ResolveRating(x.Doc, queryStoreId, defaultStoreIdSnapshot).ReviewCount)
                .ThenByDescending(x => x.Score)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId),
            _ => matched
                .OrderByDescending(x => x.Score)
                .ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Doc.ProductRootId)
        };

        var hits = ordered
            .Skip(PagingHelper.GetSkip(page, pageSize))
            .Take(pageSize)
            .Select(x =>
            {
                var localized = ResolveTranslation(x.Doc, normalizedCulture);
                var rating = ResolveRating(x.Doc, queryStoreId, defaultStoreIdSnapshot);
                return new SearchHit
                {
                    ProductRootId = x.Doc.ProductRootId,
                    DefaultProductId = x.Doc.DefaultProductId,
                    Name = !string.IsNullOrWhiteSpace(localized?.Name) ? localized.Name : x.Doc.Name,
                    Sku = x.Doc.Sku,
                    RootUrl = !string.IsNullOrWhiteSpace(localized?.RootUrl) ? localized.RootUrl : x.Doc.RootUrl,
                    ImageUrl = x.Doc.ImageUrl,
                    MinPrice = x.Doc.MinPrice,
                    MaxPrice = x.Doc.MaxPrice,
                    InStock = SearchBundleAvailabilityHelper.EvaluateInStock(
                        x.Doc.IsDigitalProduct,
                        x.Doc.HasNoWarehousesUnrestrictedInStock,
                        x.Doc.InStockWarehouseIds,
                        allowedWarehouseIds),
                    Score = Math.Round(x.Score, 4),
                    ProductTypeName = x.Doc.ProductTypeName,
                    CollectionNames = x.Doc.CollectionNames,
                    AverageRating = rating.ReviewCount > 0 ? rating.AverageRating : null,
                    ReviewCount = rating.ReviewCount
                };
            })
            .ToList();

        sw.Stop();
        return new SearchResult
        {
            ProviderKey = ProviderKey,
            TotalCount = matched.Count,
            Page = page,
            PageSize = pageSize,
            DurationMs = sw.ElapsedMilliseconds,
            Hits = hits,
            Facets = facets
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

        await EnsureInitializedAsync(ct);
        HashSet<Guid>? allowedProductIds = null;
        if (multiStoreService != null && storeId.HasValue && storeId.Value != Guid.Empty)
        {
            allowedProductIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeId.Value, ct);
        }

        var trimmed = prefix.Trim();
        if (trimmed.Length > SearchTextAnalyzer.MaxQueryLength)
        {
            trimmed = trimmed[..SearchTextAnalyzer.MaxQueryLength];
        }

        var analyzed = SearchTextAnalyzer.AnalyzeQuery(trimmed, culture);
        var stemmedSingle = analyzed.Count == 1 && analyzed[0].Stem.Length >= 3 ? analyzed[0].Stem : null;
        var limit = Math.Clamp(maxResults, 1, 20);
        var nowUtc = DateTime.UtcNow;
        var normalizedCulture = NormalizeCulture(culture);

        _lock.EnterReadLock();
        try
        {
            return _documents.Values
                .Where(d => IsDocumentPublished(d, nowUtc) &&
                            (allowedProductIds == null || allowedProductIds.Contains(d.ProductRootId)))
                .Select(d => ResolveDisplayName(d, normalizedCulture))
                .Where(name =>
                    name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                    (stemmedSingle != null && SearchTextAnalyzer.Tokenize(name).Any(t =>
                        string.Equals(SearchTextAnalyzer.Stem(t), stemmedSingle, StringComparison.Ordinal))))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(n => n.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToList();
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public override async Task IndexProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _rebuildInProgress) > 0)
        {
            lock (_pendingRebuildMutationsLock)
            {
                if (Volatile.Read(ref _rebuildInProgress) > 0)
                {
                    _pendingRebuildMutations[productRootId] = true;
                }
            }
        }

        await IndexProductCoreAsync(productRootId, recordIfRebuilding: true, ct);
    }

    private async Task IndexProductCoreAsync(Guid productRootId, bool recordIfRebuilding, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        ProductRoot? root;
        List<ProductRootTranslation> translations;
        Dictionary<Guid, HashSet<Guid>> explodedBundleWarehouses;
        Dictionary<Guid, SearchProductMetricsHelper.StoreMetricsBreakdown<int>> salesByRoot;
        Dictionary<Guid, SearchProductMetricsHelper.StoreMetricsBreakdown<SearchProductMetricsHelper.RatingAccumulator>> ratingsByRoot;
        Dictionary<Guid, Dictionary<Guid, int>> collectionSortsByRoot;
        Guid? defaultStoreId;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (root, translations, explodedBundleWarehouses, salesByRoot, ratingsByRoot, collectionSortsByRoot, defaultStoreId) =
                await scope.ExecuteWithContextAsync(async db =>
                {
                    var found = await db.RootProducts
                        .AsNoTracking()
                        .Include(pr => pr.ProductType)
                        .Include(pr => pr.Collections)
                        .Include(pr => pr.ProductRootTags)
                            .ThenInclude(prt => prt.ProductTag)
                        .Include(pr => pr.ProductRootWarehouses)
                        .Include(pr => pr.Products)
                            .ThenInclude(p => p.Filters)
                                .ThenInclude(f => f.ParentGroup)
                        .Include(pr => pr.Products)
                            .ThenInclude(p => p.ProductWarehouses)
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(pr => pr.Id == productRootId, ct);

                    if (found == null)
                    {
                        return (
                            (ProductRoot?)null,
                            new List<ProductRootTranslation>(),
                            new Dictionary<Guid, HashSet<Guid>>(),
                            new Dictionary<Guid, SearchProductMetricsHelper.StoreMetricsBreakdown<int>>(),
                            new Dictionary<Guid, SearchProductMetricsHelper.StoreMetricsBreakdown<SearchProductMetricsHelper.RatingAccumulator>>(),
                            new Dictionary<Guid, Dictionary<Guid, int>>(),
                            (Guid?)null);
                    }

                    var tr = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductRootId == productRootId)
                        .ToListAsync(ct);

                    var bundleIds = found.Products
                        .Where(p => p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                        .Select(p => p.Id)
                        .ToList();

                    var bundleWarehouses = bundleIds.Count > 0
                        ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(db, bundleIds, ct)
                        : new Dictionary<Guid, HashSet<Guid>>();

                    Guid[] targetIds = [productRootId];
                    var sales = await SearchProductMetricsHelper.LoadSalesQuantityByRootAndStoreAsync(db, targetIds, ct);
                    var ratings = await SearchProductMetricsHelper.LoadApprovedRatingsByRootAndStoreAsync(db, targetIds, ct);
                    var collectionSorts = await SearchProductMetricsHelper.LoadAllCollectionSortOrdersByRootAsync(db, targetIds, ct);
                    var defStore = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => (Guid?)s.Id)
                        .FirstOrDefaultAsync(ct);

                    return (found, tr, bundleWarehouses, sales, ratings, collectionSorts, defStore);
                });
            scope.Complete();
        }

        _lock.EnterWriteLock();
        try
        {
            if (recordIfRebuilding && Volatile.Read(ref _rebuildInProgress) > 0)
            {
                lock (_pendingRebuildMutationsLock)
                {
                    if (Volatile.Read(ref _rebuildInProgress) > 0)
                    {
                        _pendingRebuildMutations[productRootId] = true;
                    }
                }
            }

            if (defaultStoreId.HasValue)
            {
                _defaultStoreId = defaultStoreId;
            }

            RemoveDocumentUnlocked(productRootId);
            if (root != null && !root.NoIndex && root.IsCurrentlyPublished(nowUtc) && root.Products.Count > 0)
            {
                salesByRoot.TryGetValue(root.Id, out var salesBreakdown);
                ratingsByRoot.TryGetValue(root.Id, out var ratingBreakdown);
                collectionSortsByRoot.TryGetValue(root.Id, out var collSorts);
                AddDocumentUnlocked(BuildDoc(
                    root,
                    translations,
                    explodedBundleWarehouses,
                    salesBreakdown,
                    ratingBreakdown,
                    collSorts));
            }

            _lastUpdatedUtc = DateTime.UtcNow;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public override Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        _lock.EnterWriteLock();
        try
        {
            if (Volatile.Read(ref _rebuildInProgress) > 0)
            {
                lock (_pendingRebuildMutationsLock)
                {
                    if (Volatile.Read(ref _rebuildInProgress) > 0)
                    {
                        _pendingRebuildMutations[productRootId] = false;
                    }
                }
            }

            RemoveDocumentUnlocked(productRootId);
            _lastUpdatedUtc = DateTime.UtcNow;
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    public override async Task RebuildIndexAsync(CancellationToken ct = default)
    {
        await _initLock.WaitAsync(ct);
        try
        {
            await RebuildIndexCoreAsync(ct);
        }
        finally
        {
            try
            {
                _initLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Provider was disposed while rebuild was completing.
            }
        }
    }

    private async Task RebuildIndexCoreAsync(CancellationToken ct)
    {
        // Track concurrent IndexProductAsync / RemoveProductAsync mutations that arrive while the DB snapshot
        // is being read so swapping _documents never resurrects removed products or clobbers fresher updates.
        var rebuildMarked = false;
        lock (_pendingRebuildMutationsLock)
        {
            _pendingRebuildMutations.Clear();
            Interlocked.Increment(ref _rebuildInProgress);
            rebuildMarked = true;
        }

        List<Guid> dirtyIdsToReplay = [];
        try
        {
            var nowUtc = DateTime.UtcNow;
            List<ProductRoot> roots;
            Dictionary<Guid, List<ProductRootTranslation>> translationsByRoot;
            Dictionary<Guid, HashSet<Guid>> explodedBundleWarehouses;
            Dictionary<Guid, SearchProductMetricsHelper.StoreMetricsBreakdown<int>> salesByRoot;
            Dictionary<Guid, SearchProductMetricsHelper.StoreMetricsBreakdown<SearchProductMetricsHelper.RatingAccumulator>> ratingsByRoot;
            Dictionary<Guid, Dictionary<Guid, int>> collectionSortsByRoot;
            Guid? defaultStoreId;

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (roots, translationsByRoot, explodedBundleWarehouses, salesByRoot, ratingsByRoot, collectionSortsByRoot, defaultStoreId) =
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        var foundRoots = await db.RootProducts
                            .AsNoTracking()
                            .Where(pr => !pr.NoIndex &&
                                         pr.Status == ProductStatus.Active &&
                                         (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                         (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc))
                            .Include(pr => pr.ProductType)
                            .Include(pr => pr.Collections)
                            .Include(pr => pr.ProductRootTags)
                                .ThenInclude(prt => prt.ProductTag)
                            .Include(pr => pr.ProductRootWarehouses)
                            .Include(pr => pr.Products)
                                .ThenInclude(p => p.Filters)
                                    .ThenInclude(f => f.ParentGroup)
                            .Include(pr => pr.Products)
                                .ThenInclude(p => p.ProductWarehouses)
                            .AsSplitQuery()
                            .ToListAsync(ct);

                        var rootIds = foundRoots.Select(r => r.Id).ToList();
                        var allTranslations = new List<ProductRootTranslation>();
                        foreach (var chunk in rootIds.Chunk(500))
                        {
                            var chunkIds = chunk.ToList();
                            var rows = await db.ProductRootTranslations
                                .AsNoTracking()
                                .Where(t => chunkIds.Contains(t.ProductRootId))
                                .ToListAsync(ct);
                            allTranslations.AddRange(rows);
                        }

                        var bundleIds = foundRoots
                            .SelectMany(r => r.Products)
                            .Where(p => p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                            .Select(p => p.Id)
                            .ToList();

                        var bundleWarehouses = bundleIds.Count > 0
                            ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(db, bundleIds, ct)
                            : new Dictionary<Guid, HashSet<Guid>>();

                        var sales = await SearchProductMetricsHelper.LoadSalesQuantityByRootAndStoreAsync(db, rootIds, ct);
                        var ratings = await SearchProductMetricsHelper.LoadApprovedRatingsByRootAndStoreAsync(db, rootIds, ct);
                        var collectionSorts = await SearchProductMetricsHelper.LoadAllCollectionSortOrdersByRootAsync(db, rootIds, ct);
                        var defStore = await db.MerchelloStores
                            .AsNoTracking()
                            .Where(s => s.IsDefault)
                            .Select(s => (Guid?)s.Id)
                            .FirstOrDefaultAsync(ct);

                        return (
                            foundRoots,
                            allTranslations.GroupBy(t => t.ProductRootId).ToDictionary(g => g.Key, g => g.ToList()),
                            bundleWarehouses,
                            sales,
                            ratings,
                            collectionSorts,
                            defStore);
                    });
                scope.Complete();
            }

            _lock.EnterWriteLock();
            try
            {
                _defaultStoreId = defaultStoreId;
                _documents.Clear();
                _invertedIndex.Clear();
                _stemIndex.Clear();
                _sortedTerms.Clear();
                foreach (var root in roots)
                {
                    if (root.Products.Count > 0)
                    {
                        translationsByRoot.TryGetValue(root.Id, out var rootTranslations);
                        salesByRoot.TryGetValue(root.Id, out var salesBreakdown);
                        ratingsByRoot.TryGetValue(root.Id, out var ratingBreakdown);
                        collectionSortsByRoot.TryGetValue(root.Id, out var collSorts);
                        AddDocumentUnlocked(BuildDoc(
                            root,
                            rootTranslations,
                            explodedBundleWarehouses,
                            salesBreakdown,
                            ratingBreakdown,
                            collSorts));
                    }
                }

                // Atomically drain concurrent mutations under the same write lock: apply removals immediately
                // so removed products are never transiently visible, and collect dirty upserts to replay from DB.
                Dictionary<Guid, bool> capturedMutations;
                lock (_pendingRebuildMutationsLock)
                {
                    capturedMutations = _pendingRebuildMutations;
                    _pendingRebuildMutations = [];
                    Interlocked.Decrement(ref _rebuildInProgress);
                    rebuildMarked = false;
                }

                foreach (var (mutatedRootId, shouldReindex) in capturedMutations)
                {
                    if (!shouldReindex)
                    {
                        RemoveDocumentUnlocked(mutatedRootId);
                    }
                    else
                    {
                        dirtyIdsToReplay.Add(mutatedRootId);
                    }
                }

                Volatile.Write(ref _initialized, true);
                Interlocked.Increment(ref _rebuildCount);
                _lastRebuiltUtc = DateTime.UtcNow;
                _lastUpdatedUtc = _lastRebuiltUtc;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }
        finally
        {
            if (rebuildMarked)
            {
                lock (_pendingRebuildMutationsLock)
                {
                    _pendingRebuildMutations.Clear();
                    Interlocked.Decrement(ref _rebuildInProgress);
                }
            }
        }

        // Replay products modified concurrently during the rebuild snapshot so latest DB state wins.
        foreach (var dirtyRootId in dirtyIdsToReplay)
        {
            await IndexProductCoreAsync(dirtyRootId, recordIfRebuilding: false, ct);
        }
    }

    public override async Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        _lock.EnterReadLock();
        try
        {
            return new SearchIndexStats
            {
                ProviderKey = ProviderKey,
                IndexedDocumentCount = _documents.Count,
                LastRebuiltUtc = _lastRebuiltUtc,
                LastUpdatedUtc = _lastUpdatedUtc,
                IsHealthy = true,
                StatusMessage = $"Indexed {_documents.Count} products ({_invertedIndex.Count} unique terms)"
            };
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _initialized))
        {
            return;
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _initialized))
            {
                return;
            }

            await RebuildIndexCoreAsync(ct);
        }
        finally
        {
            try
            {
                _initLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Provider was disposed while initialization was completing.
            }
        }
    }

    private HashSet<Guid> SelectCandidatesUnlocked(
        List<SearchTextAnalyzer.AnalyzedQueryToken> queryTokens,
        bool includeFuzzyForAll,
        out Dictionary<string, List<(string MatchedTerm, int EditDistance)>> fuzzyTermsByQueryToken)
    {
        fuzzyTermsByQueryToken = new Dictionary<string, List<(string MatchedTerm, int EditDistance)>>(StringComparer.Ordinal);
        HashSet<Guid>? candidateIds = null;

        foreach (var qToken in queryTokens)
        {
            var tokenMatches = new HashSet<Guid>();
            var hasExactOrStemMatch = false;

            // 1. Exact + bounded sorted prefix range matches
            if (qToken.Raw.Length > 0 && qToken.Raw[^1] < char.MaxValue)
            {
                var upperBound = qToken.Raw[..^1] + (char)(qToken.Raw[^1] + 1);
                var prefixCount = 0;
                foreach (var term in _sortedTerms.GetViewBetween(qToken.Raw, upperBound))
                {
                    if (!term.StartsWith(qToken.Raw, StringComparison.Ordinal))
                    {
                        break;
                    }

                    if (_invertedIndex.TryGetValue(term, out var postings))
                    {
                        tokenMatches.UnionWith(postings);
                        if (string.Equals(term, qToken.Raw, StringComparison.Ordinal))
                        {
                            hasExactOrStemMatch = true;
                        }
                    }

                    if (++prefixCount >= MaxPrefixExpandedTerms)
                    {
                        break;
                    }
                }
            }
            else if (_invertedIndex.TryGetValue(qToken.Raw, out var exactPostings))
            {
                tokenMatches.UnionWith(exactPostings);
                hasExactOrStemMatch = true;
            }

            // 2. Stemmed matches (e.g. "hoodies" -> stem "hoodi" matches "hoodie")
            if (_stemIndex.TryGetValue(qToken.Stem, out var stemPostings))
            {
                tokenMatches.UnionWith(stemPostings);
                hasExactOrStemMatch = true;
            }

            // 3. Bounded Damerau-Levenshtein fuzzy typo fallback (capped by query token count, length, and match count)
            if (qToken.MaxFuzzyDistance > 0 &&
                queryTokens.Count <= MaxFuzzyQueryTokens &&
                qToken.Raw.Length <= MaxFuzzyTokenLength &&
                (includeFuzzyForAll || !hasExactOrStemMatch))
            {
                var fuzzyList = new List<(string MatchedTerm, int EditDistance)>();

                foreach (var term in _sortedTerms)
                {
                    if (SearchTextAnalyzer.TryFuzzyMatch(qToken.Raw, term, out var dist))
                    {
                        fuzzyList.Add((term, dist));
                        if (_invertedIndex.TryGetValue(term, out var fuzzyPostings))
                        {
                            tokenMatches.UnionWith(fuzzyPostings);
                        }

                        if (fuzzyList.Count >= MaxFuzzyExpandedTerms)
                        {
                            break;
                        }
                    }
                }

                // Also fuzzy-match against stems (e.g., typo in plural "hoddies" -> stem "hoddi" matches stem "hoodi")
                if (fuzzyList.Count < MaxFuzzyExpandedTerms &&
                    qToken.Stem.Length >= 5 &&
                    !string.Equals(qToken.Stem, qToken.Raw, StringComparison.Ordinal))
                {
                    foreach (var (indexedStem, stemDocs) in _stemIndex)
                    {
                        if (SearchTextAnalyzer.TryFuzzyMatch(qToken.Stem, indexedStem, out var dist))
                        {
                            fuzzyList.Add((indexedStem, dist));
                            tokenMatches.UnionWith(stemDocs);
                            if (fuzzyList.Count >= MaxFuzzyExpandedTerms)
                            {
                                break;
                            }
                        }
                    }
                }

                if (fuzzyList.Count > 0)
                {
                    fuzzyTermsByQueryToken[qToken.Raw] = fuzzyList;
                }
            }

            if (candidateIds == null)
            {
                candidateIds = tokenMatches;
            }
            else
            {
                candidateIds.IntersectWith(tokenMatches);
            }

            if (candidateIds.Count == 0)
            {
                break;
            }
        }

        return candidateIds ?? [];
    }

    private void AddDocumentUnlocked(IndexedProductDoc doc)
    {
        _documents[doc.ProductRootId] = doc;
        foreach (var token in doc.TermWeights.Keys)
        {
            if (!_invertedIndex.TryGetValue(token, out var set))
            {
                set = [];
                _invertedIndex[token] = set;
                _sortedTerms.Add(token);
            }
            set.Add(doc.ProductRootId);
        }

        foreach (var stem in doc.StemWeights.Keys)
        {
            if (!_stemIndex.TryGetValue(stem, out var set))
            {
                set = [];
                _stemIndex[stem] = set;
            }
            set.Add(doc.ProductRootId);
        }
    }

    private void RemoveDocumentUnlocked(Guid productRootId)
    {
        if (!_documents.Remove(productRootId, out var oldDoc))
        {
            return;
        }

        foreach (var token in oldDoc.TermWeights.Keys)
        {
            if (_invertedIndex.TryGetValue(token, out var set))
            {
                set.Remove(productRootId);
                if (set.Count == 0)
                {
                    _invertedIndex.Remove(token);
                    _sortedTerms.Remove(token);
                }
            }
        }

        foreach (var stem in oldDoc.StemWeights.Keys)
        {
            if (_stemIndex.TryGetValue(stem, out var set))
            {
                set.Remove(productRootId);
                if (set.Count == 0)
                {
                    _stemIndex.Remove(stem);
                }
            }
        }
    }

    private double ComputeBm25Score(
        IndexedProductDoc doc,
        List<SearchTextAnalyzer.AnalyzedQueryToken> queryTokens,
        Dictionary<string, List<(string MatchedTerm, int EditDistance)>>? fuzzyTermsByQueryToken,
        int totalDocs)
    {
        double score = 0;
        foreach (var qToken in queryTokens)
        {
            double bestTermScore = 0;

            // 1. Exact and prefix matches on raw indexed terms
            foreach (var (term, weight) in doc.TermWeights)
            {
                if (!term.StartsWith(qToken.Raw, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var df = _invertedIndex.TryGetValue(term, out var postings) ? postings.Count : 1;
                var idf = Math.Log(1.0 + ((totalDocs - df + 0.5) / (df + 0.5)));
                var exactBoost = string.Equals(term, qToken.Raw, StringComparison.OrdinalIgnoreCase) ? 1.5 : 1.0;
                var candidate = weight * Math.Max(0.1, idf) * exactBoost;
                if (candidate > bestTermScore)
                {
                    bestTermScore = candidate;
                }
            }

            // 2. Stemmed match (e.g. "hoodies" matching "hoodie")
            if (doc.StemWeights.TryGetValue(qToken.Stem, out var stemWeight))
            {
                var df = _stemIndex.TryGetValue(qToken.Stem, out var stemPostings) ? stemPostings.Count : 1;
                var idf = Math.Log(1.0 + ((totalDocs - df + 0.5) / (df + 0.5)));
                var candidate = stemWeight * Math.Max(0.1, idf) * 1.25;
                if (candidate > bestTermScore)
                {
                    bestTermScore = candidate;
                }
            }

            // 3. Fuzzy typo match (ranked strictly below exact/stem/prefix)
            if (fuzzyTermsByQueryToken != null &&
                fuzzyTermsByQueryToken.TryGetValue(qToken.Raw, out var fuzzyMatches))
            {
                foreach (var (matchedTerm, editDistance) in fuzzyMatches)
                {
                    var fuzzyMultiplier = editDistance == 1 ? 0.65 : 0.45;
                    if (doc.TermWeights.TryGetValue(matchedTerm, out var termWeight))
                    {
                        var df = _invertedIndex.TryGetValue(matchedTerm, out var postings) ? postings.Count : 1;
                        var idf = Math.Log(1.0 + ((totalDocs - df + 0.5) / (df + 0.5)));
                        var candidate = termWeight * Math.Max(0.1, idf) * fuzzyMultiplier;
                        if (candidate > bestTermScore)
                        {
                            bestTermScore = candidate;
                        }
                    }
                    else if (doc.StemWeights.TryGetValue(matchedTerm, out var fStemWeight))
                    {
                        var df = _stemIndex.TryGetValue(matchedTerm, out var postings) ? postings.Count : 1;
                        var idf = Math.Log(1.0 + ((totalDocs - df + 0.5) / (df + 0.5)));
                        var candidate = fStemWeight * Math.Max(0.1, idf) * fuzzyMultiplier * 0.9;
                        if (candidate > bestTermScore)
                        {
                            bestTermScore = candidate;
                        }
                    }
                }
            }

            if (bestTermScore <= 0)
            {
                return 0;
            }

            score += bestTermScore;
        }

        return score;
    }

    private static int ResolveFeaturedSortOrder(IndexedProductDoc doc, Guid? primaryCollectionId)
    {
        if (primaryCollectionId.HasValue &&
            doc.CollectionSortOrders.TryGetValue(primaryCollectionId.Value, out var explicitOrder))
        {
            return explicitOrder;
        }

        return doc.DefaultFeaturedSortOrder;
    }

    private static int ResolveSalesQuantity(IndexedProductDoc doc, Guid? storeId, Guid? defaultStoreId)
    {
        if (!storeId.HasValue)
        {
            return doc.GlobalSalesQuantity;
        }

        var qty = doc.SalesByStore.GetValueOrDefault(storeId.Value);
        if (defaultStoreId.HasValue && storeId.Value == defaultStoreId.Value)
        {
            qty += doc.LegacyNullStoreSales;
        }

        return qty;
    }

    private static SearchProductMetricsHelper.RatingSummary ResolveRating(
        IndexedProductDoc doc,
        Guid? storeId,
        Guid? defaultStoreId)
    {
        if (!storeId.HasValue)
        {
            return doc.GlobalRating.ToSummary();
        }

        doc.RatingsByStore.TryGetValue(storeId.Value, out var storeAcc);
        if (defaultStoreId.HasValue && storeId.Value == defaultStoreId.Value)
        {
            var merged = new SearchProductMetricsHelper.RatingAccumulator(
                storeAcc.Sum + doc.LegacyNullStoreRating.Sum,
                storeAcc.Count + doc.LegacyNullStoreRating.Count);
            return merged.ToSummary();
        }

        return storeAcc.ToSummary();
    }

    private static bool IsDocumentPublished(IndexedProductDoc doc, DateTime nowUtc) =>
        (!doc.PublishAtUtc.HasValue || doc.PublishAtUtc.Value <= nowUtc) &&
        (!doc.UnpublishAtUtc.HasValue || doc.UnpublishAtUtc.Value > nowUtc);

    private static bool MatchesFilters(
        IndexedProductDoc doc,
        SearchQuery query,
        HashSet<Guid>? allowedProductIds,
        HashSet<Guid>? allowedWarehouseIds,
        DateTime nowUtc)
    {
        if (!IsDocumentPublished(doc, nowUtc))
        {
            return false;
        }

        if (allowedProductIds != null && !allowedProductIds.Contains(doc.ProductRootId))
        {
            return false;
        }

        if (query.ProductTypeIds is { Count: > 0 } typeIds && !typeIds.Contains(doc.ProductTypeId))
        {
            return false;
        }

        if (query.CollectionIds is { Count: > 0 } collIds && !doc.CollectionIds.Any(id => collIds.Contains(id)))
        {
            return false;
        }

        if (query.FilterIds is { Count: > 0 } filterIds && !doc.FilterIds.Any(id => filterIds.Contains(id)))
        {
            return false;
        }

        if (query.MinPrice.HasValue && doc.MaxPrice < query.MinPrice.Value)
        {
            return false;
        }

        if (query.MaxPrice.HasValue && doc.MinPrice > query.MaxPrice.Value)
        {
            return false;
        }

        if (query.InStockOnly == true &&
            !SearchBundleAvailabilityHelper.EvaluateInStock(
                doc.IsDigitalProduct,
                doc.HasNoWarehousesUnrestrictedInStock,
                doc.InStockWarehouseIds,
                allowedWarehouseIds))
        {
            return false;
        }

        return true;
    }

    private static IndexedProductDoc BuildDoc(
        ProductRoot root,
        List<ProductRootTranslation>? translations,
        IReadOnlyDictionary<Guid, HashSet<Guid>> explodedBundleWarehouses,
        SearchProductMetricsHelper.StoreMetricsBreakdown<int> salesBreakdown,
        SearchProductMetricsHelper.StoreMetricsBreakdown<SearchProductMetricsHelper.RatingAccumulator> ratingBreakdown,
        Dictionary<Guid, int>? collectionSortOrders)
    {
        var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
        var nowUtc = DateTime.UtcNow;
        var minPrice = root.Products.Min(p => p.GetEffectiveSalePricing(nowUtc).EffectivePrice);
        var maxPrice = root.Products.Max(p => p.GetEffectiveSalePricing(nowUtc).EffectivePrice);
        var dateCreated = root.Products.Min(p => p.DateCreated);

        SearchBundleAvailabilityHelper.CollectRootAvailability(
            root,
            explodedBundleWarehouses,
            out var hasNoWarehousesUnrestrictedInStock,
            out var inStockWarehouseIds);
        var inStock = SearchBundleAvailabilityHelper.EvaluateInStock(
            root.IsDigitalProduct,
            hasNoWarehousesUnrestrictedInStock,
            inStockWarehouseIds,
            allowedWarehouseIds: null);

        var weights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var stemWeights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        AddFieldTokens(weights, stemWeights, root.RootName, 5.0);
        foreach (var p in root.Products)
        {
            AddFieldTokens(weights, stemWeights, p.Sku, 6.0);
            AddFieldTokens(weights, stemWeights, p.Name, 3.0);
        }
        AddFieldTokens(weights, stemWeights, root.Vendor, 3.0);
        foreach (var prt in root.ProductRootTags)
        {
            AddFieldTokens(weights, stemWeights, prt.ProductTag?.Name, 3.0);
        }
        AddFieldTokens(weights, stemWeights, root.ProductType?.Name, 2.5);
        foreach (var c in root.Collections)
        {
            AddFieldTokens(weights, stemWeights, c.Name, 2.5);
        }
        AddFieldTokens(weights, stemWeights, root.Description, 1.0);

        var localizedFields = new Dictionary<string, LocalizedDocFields>(StringComparer.OrdinalIgnoreCase);
        if (translations is { Count: > 0 })
        {
            foreach (var tr in translations)
            {
                if (string.IsNullOrWhiteSpace(tr.Culture))
                {
                    continue;
                }

                localizedFields[tr.Culture.Trim()] = new LocalizedDocFields(tr.RootName, tr.RootUrl);
                AddFieldTokens(weights, stemWeights, tr.RootName, 5.0);
                AddFieldTokens(weights, stemWeights, tr.Description, 1.0);
            }
        }

        var filterEntries = root.Products
            .SelectMany(p => p.Filters)
            .DistinctBy(f => f.Id)
            .Select(f => (f.Id, f.Name ?? string.Empty, f.ProductFilterGroupId, f.ParentGroup?.Name ?? "Filter"))
            .ToList();

        var sortMap = collectionSortOrders != null
            ? new Dictionary<Guid, int>(collectionSortOrders)
            : new Dictionary<Guid, int>();
        var defaultFeatured = sortMap.Count > 0 ? sortMap.Values.Min() : int.MaxValue;

        return new IndexedProductDoc
        {
            ProductRootId = root.Id,
            DefaultProductId = defaultVariant.Id,
            Name = root.RootName ?? defaultVariant.Name ?? string.Empty,
            Sku = defaultVariant.Sku,
            RootUrl = root.RootUrl,
            ImageUrl = defaultVariant.Images.FirstOrDefault() ?? root.RootImages.FirstOrDefault(),
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            DateCreatedUtc = dateCreated,
            GlobalSalesQuantity = salesBreakdown.GlobalValue,
            LegacyNullStoreSales = salesBreakdown.LegacyNullStoreValue,
            SalesByStore = salesBreakdown.ByStore ?? [],
            GlobalRating = ratingBreakdown.GlobalValue,
            LegacyNullStoreRating = ratingBreakdown.LegacyNullStoreValue,
            RatingsByStore = ratingBreakdown.ByStore ?? [],
            CollectionSortOrders = sortMap,
            DefaultFeaturedSortOrder = defaultFeatured,
            InStock = inStock,
            IsDigitalProduct = root.IsDigitalProduct,
            HasNoWarehousesUnrestrictedInStock = hasNoWarehousesUnrestrictedInStock,
            InStockWarehouseIds = inStockWarehouseIds,
            PublishAtUtc = root.PublishAtUtc,
            UnpublishAtUtc = root.UnpublishAtUtc,
            ProductTypeId = root.ProductTypeId,
            ProductTypeName = root.ProductType?.Name,
            CollectionIds = root.Collections.Select(c => c.Id).ToList(),
            CollectionNames = root.Collections.Select(c => c.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).ToList(),
            Collections = root.Collections.Select(c => (c.Id, c.Name ?? string.Empty)).ToList(),
            FilterIds = filterEntries.Select(f => f.Id).ToList(),
            FilterEntries = filterEntries,
            LocalizedFields = localizedFields,
            TermWeights = weights,
            StemWeights = stemWeights
        };
    }

    private static string? NormalizeCulture(string? culture) =>
        string.IsNullOrWhiteSpace(culture) ? null : culture.Trim();

    private static LocalizedDocFields? ResolveTranslation(IndexedProductDoc doc, string? normalizedCulture)
    {
        if (string.IsNullOrWhiteSpace(normalizedCulture) || doc.LocalizedFields.Count == 0)
        {
            return null;
        }

        if (doc.LocalizedFields.TryGetValue(normalizedCulture, out var exact))
        {
            return exact;
        }

        var neutral = normalizedCulture.Split('-')[0];
        if (!string.IsNullOrWhiteSpace(neutral))
        {
            foreach (var kvp in doc.LocalizedFields)
            {
                if (string.Equals(kvp.Key, neutral, StringComparison.OrdinalIgnoreCase) ||
                    kvp.Key.StartsWith(neutral + "-", StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Value;
                }
            }
        }

        return null;
    }

    private static string ResolveDisplayName(IndexedProductDoc doc, string? normalizedCulture)
    {
        var tr = ResolveTranslation(doc, normalizedCulture);
        return !string.IsNullOrWhiteSpace(tr?.Name) ? tr.Name : doc.Name;
    }

    private static void AddFieldTokens(
        Dictionary<string, double> weights,
        Dictionary<string, double> stemWeights,
        string? text,
        double boost)
    {
        foreach (var token in SearchTextAnalyzer.Tokenize(text))
        {
            weights[token] = weights.TryGetValue(token, out var existing) ? existing + boost : boost;

            var stem = SearchTextAnalyzer.Stem(token);
            if (!string.IsNullOrEmpty(stem))
            {
                stemWeights[stem] = stemWeights.TryGetValue(stem, out var existingStem) ? existingStem + boost : boost;
            }
        }
    }

    private static List<SearchFacetGroup> BuildFacets(List<(IndexedProductDoc Doc, double Score)> matched)
    {
        var facets = new List<SearchFacetGroup>();

        var typeBuckets = matched
            .Where(x => !string.IsNullOrEmpty(x.Doc.ProductTypeName))
            .GroupBy(x => (x.Doc.ProductTypeId, x.Doc.ProductTypeName!))
            .Select(g => new SearchFacetValue { Key = g.Key.ProductTypeId.ToString(), Label = g.Key.Item2, Count = g.Count() })
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label)
            .ToList();

        if (typeBuckets.Count > 0)
        {
            facets.Add(new SearchFacetGroup { Key = "productType", Label = "Product Type", Values = typeBuckets });
        }

        var collBuckets = matched
            .SelectMany(x => x.Doc.Collections)
            .Where(c => !string.IsNullOrEmpty(c.Name))
            .GroupBy(c => c)
            .Select(g => new SearchFacetValue { Key = g.Key.Id.ToString(), Label = g.Key.Name, Count = g.Count() })
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label)
            .ToList();

        if (collBuckets.Count > 0)
        {
            facets.Add(new SearchFacetGroup { Key = "collection", Label = "Collection", Values = collBuckets });
        }

        var filterGroups = matched
            .SelectMany(x => x.Doc.FilterEntries)
            .Where(f => !string.IsNullOrEmpty(f.Name))
            .GroupBy(f => (f.GroupId, f.GroupName))
            .OrderBy(g => g.Key.GroupName);

        foreach (var fg in filterGroups)
        {
            var values = fg
                .GroupBy(f => (f.Id, f.Name))
                .Select(g => new SearchFacetValue { Key = g.Key.Id.ToString(), Label = g.Key.Name, Count = g.Count() })
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Label)
                .ToList();

            if (values.Count > 0)
            {
                facets.Add(new SearchFacetGroup
                {
                    Key = $"filter:{fg.Key.GroupId}",
                    Label = fg.Key.GroupName,
                    Values = values
                });
            }
        }

        return facets;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _initLock.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }

        try
        {
            _lock.Dispose();
        }
        catch (SynchronizationLockException)
        {
            // A concurrent reader/writer still holds the lock; GC will reclaim once released.
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }

        GC.SuppressFinalize(this);
    }

    private sealed record LocalizedDocFields(string? Name, string? RootUrl);

    private sealed class IndexedProductDoc
    {
        public Guid ProductRootId { get; init; }
        public Guid DefaultProductId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string? Sku { get; init; }
        public string? RootUrl { get; init; }
        public string? ImageUrl { get; init; }
        public decimal MinPrice { get; init; }
        public decimal MaxPrice { get; init; }
        public DateTime DateCreatedUtc { get; init; }
        public int GlobalSalesQuantity { get; init; }
        public int LegacyNullStoreSales { get; init; }
        public Dictionary<Guid, int> SalesByStore { get; init; } = [];
        public SearchProductMetricsHelper.RatingAccumulator GlobalRating { get; init; }
        public SearchProductMetricsHelper.RatingAccumulator LegacyNullStoreRating { get; init; }
        public Dictionary<Guid, SearchProductMetricsHelper.RatingAccumulator> RatingsByStore { get; init; } = [];
        public Dictionary<Guid, int> CollectionSortOrders { get; init; } = [];
        public int DefaultFeaturedSortOrder { get; init; } = int.MaxValue;
        public bool InStock { get; init; }
        public bool IsDigitalProduct { get; init; }
        public bool HasNoWarehousesUnrestrictedInStock { get; init; }
        public HashSet<Guid> InStockWarehouseIds { get; init; } = [];
        public DateTime? PublishAtUtc { get; init; }
        public DateTime? UnpublishAtUtc { get; init; }
        public Guid ProductTypeId { get; init; }
        public string? ProductTypeName { get; init; }
        public List<Guid> CollectionIds { get; init; } = [];
        public List<string> CollectionNames { get; init; } = [];
        public List<(Guid Id, string Name)> Collections { get; init; } = [];
        public List<Guid> FilterIds { get; init; } = [];
        public List<(Guid Id, string Name, Guid GroupId, string GroupName)> FilterEntries { get; init; } = [];
        public Dictionary<string, LocalizedDocFields> LocalizedFields { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> TermWeights { get; init; } = [];
        public Dictionary<string, double> StemWeights { get; init; } = [];
    }
}
