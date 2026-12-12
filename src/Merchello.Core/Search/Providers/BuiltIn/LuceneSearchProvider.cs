using System.Diagnostics;
using System.Text.RegularExpressions;
using Merchello.Core.Data;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Built-in high-speed tokenized BM25/TF-IDF inverted-index search provider (<c>lucene</c>) (P5.4).
/// Supports live incremental product updates (<see cref="IndexProductAsync"/> / <see cref="RemoveProductAsync"/>),
/// full index rebuilds, weighted field relevance scoring, prefix autocomplete suggestions, and faceted counts.
/// </summary>
public partial class LuceneSearchProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloMultiStoreService? multiStoreService = null) : SearchProviderBase, IDisposable
{
    public const string ProviderKey = "lucene";
    private const int MaxQueryLength = 256;
    private const int MaxQueryTokens = 16;

    private readonly ReaderWriterLockSlim _lock = new();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly Dictionary<Guid, IndexedProductDoc> _documents = [];
    private readonly Dictionary<string, HashSet<Guid>> _invertedIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _sortedTerms = new(StringComparer.Ordinal);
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
        Description: "High-speed tokenized BM25 inverted-index search with weighted fields, facets, prefix suggestions, and live incremental updates.",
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
        if (rawQuery != null && rawQuery.Length > MaxQueryLength)
        {
            rawQuery = rawQuery[..MaxQueryLength];
        }

        var queryTokens = Tokenize(rawQuery)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxQueryTokens)
            .ToList();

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

        List<(IndexedProductDoc Doc, double Score)> matched = [];
        _lock.EnterReadLock();
        try
        {
            IEnumerable<IndexedProductDoc> candidates;
            if (queryTokens.Count == 0)
            {
                candidates = _documents.Values;
            }
            else
            {
                // Candidate selection: O(log V + M) sorted prefix range lookup across inverted index
                HashSet<Guid>? candidateIds = null;
                foreach (var qToken in queryTokens)
                {
                    var tokenMatches = new HashSet<Guid>();
                    if (qToken.Length > 0 && qToken[^1] < char.MaxValue)
                    {
                        var upperBound = qToken[..^1] + (char)(qToken[^1] + 1);
                        foreach (var term in _sortedTerms.GetViewBetween(qToken, upperBound))
                        {
                            if (!term.StartsWith(qToken, StringComparison.Ordinal))
                            {
                                break;
                            }

                            if (_invertedIndex.TryGetValue(term, out var postings))
                            {
                                tokenMatches.UnionWith(postings);
                            }
                        }
                    }
                    else if (_invertedIndex.TryGetValue(qToken, out var exactPostings))
                    {
                        tokenMatches.UnionWith(exactPostings);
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

                candidates = candidateIds != null
                    ? candidateIds.Select(id => _documents[id])
                    : [];
            }

            var docCount = Math.Max(1, _documents.Count);
            foreach (var doc in candidates)
            {
                if (!MatchesFilters(doc, query, allowedProductIds, allowedWarehouseIds, nowUtc))
                {
                    continue;
                }

                var score = queryTokens.Count == 0 ? 1.0 : ComputeBm25Score(doc, queryTokens, docCount);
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

        var ordered = (query.SortBy ?? "relevance").ToLowerInvariant() switch
        {
            "price-asc" => matched.OrderBy(x => x.Doc.MinPrice).ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture)),
            "price-desc" => matched.OrderByDescending(x => x.Doc.MinPrice).ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture)),
            "name-asc" => matched.OrderBy(x => ResolveDisplayName(x.Doc, normalizedCulture)),
            "name-desc" => matched.OrderByDescending(x => ResolveDisplayName(x.Doc, normalizedCulture)),
            _ => matched.OrderByDescending(x => x.Score).ThenBy(x => ResolveDisplayName(x.Doc, normalizedCulture))
        };

        var hits = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x =>
            {
                var localized = ResolveTranslation(x.Doc, normalizedCulture);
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
                    CollectionNames = x.Doc.CollectionNames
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
        if (trimmed.Length > MaxQueryLength)
        {
            trimmed = trimmed[..MaxQueryLength];
        }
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
                .Where(name => name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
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
        var nowUtc = DateTime.UtcNow;
        ProductRoot? root;
        List<ProductRootTranslation> translations;
        Dictionary<Guid, HashSet<Guid>> explodedBundleWarehouses;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (root, translations, explodedBundleWarehouses) = await scope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.RootProducts
                    .AsNoTracking()
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.Filters)
                            .ThenInclude(f => f.ParentGroup)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(pr => pr.Id == productRootId, ct);

                var tr = found != null
                    ? await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => t.ProductRootId == productRootId)
                        .ToListAsync(ct)
                    : [];

                var bundleIds = found != null
                    ? found.Products
                        .Where(p => p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                        .Select(p => p.Id)
                        .ToList()
                    : [];

                var bundleWarehouses = bundleIds.Count > 0
                    ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(db, bundleIds, ct)
                    : new Dictionary<Guid, HashSet<Guid>>();

                return (found, tr, bundleWarehouses);
            });
            scope.Complete();
        }

        _lock.EnterWriteLock();
        try
        {
            RemoveDocumentUnlocked(productRootId);
            if (root != null && !root.NoIndex && root.IsCurrentlyPublished(nowUtc) && root.Products.Count > 0)
            {
                AddDocumentUnlocked(BuildDoc(root, translations, explodedBundleWarehouses));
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
        var nowUtc = DateTime.UtcNow;
        List<ProductRoot> roots;
        Dictionary<Guid, List<ProductRootTranslation>> translationsByRoot;
        Dictionary<Guid, HashSet<Guid>> explodedBundleWarehouses;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (roots, translationsByRoot, explodedBundleWarehouses) = await scope.ExecuteWithContextAsync(async db =>
            {
                var foundRoots = await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => !pr.NoIndex &&
                                 pr.Status == ProductStatus.Active &&
                                 (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                 (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc))
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.Filters)
                            .ThenInclude(f => f.ParentGroup)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .ToListAsync(ct);

                var rootIds = foundRoots.Select(r => r.Id).ToList();
                var allTranslations = rootIds.Count > 0
                    ? await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => rootIds.Contains(t.ProductRootId))
                        .ToListAsync(ct)
                    : [];

                var bundleIds = foundRoots
                    .SelectMany(r => r.Products)
                    .Where(p => p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                    .Select(p => p.Id)
                    .ToList();

                var bundleWarehouses = bundleIds.Count > 0
                    ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(db, bundleIds, ct)
                    : new Dictionary<Guid, HashSet<Guid>>();

                return (foundRoots, allTranslations.GroupBy(t => t.ProductRootId).ToDictionary(g => g.Key, g => g.ToList()), bundleWarehouses);
            });
            scope.Complete();
        }

        _lock.EnterWriteLock();
        try
        {
            _documents.Clear();
            _invertedIndex.Clear();
            _sortedTerms.Clear();
            foreach (var root in roots)
            {
                if (root.Products.Count > 0)
                {
                    translationsByRoot.TryGetValue(root.Id, out var rootTranslations);
                    AddDocumentUnlocked(BuildDoc(root, rootTranslations, explodedBundleWarehouses));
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
    }

    private double ComputeBm25Score(IndexedProductDoc doc, List<string> queryTokens, int totalDocs)
    {
        double score = 0;
        foreach (var qToken in queryTokens)
        {
            double bestTermScore = 0;
            foreach (var (term, weight) in doc.TermWeights)
            {
                if (!term.StartsWith(qToken, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var df = _invertedIndex.TryGetValue(term, out var postings) ? postings.Count : 1;
                var idf = Math.Log(1.0 + ((totalDocs - df + 0.5) / (df + 0.5)));
                var exactBoost = string.Equals(term, qToken, StringComparison.OrdinalIgnoreCase) ? 1.5 : 1.0;
                var candidate = weight * Math.Max(0.1, idf) * exactBoost;
                if (candidate > bestTermScore)
                {
                    bestTermScore = candidate;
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
        IReadOnlyDictionary<Guid, HashSet<Guid>> explodedBundleWarehouses)
    {
        var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
        var minPrice = root.Products.Min(p => p.Price);
        var maxPrice = root.Products.Max(p => p.Price);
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
        AddFieldTokens(weights, root.RootName, 5.0);
        foreach (var p in root.Products)
        {
            AddFieldTokens(weights, p.Sku, 6.0);
            AddFieldTokens(weights, p.Name, 3.0);
        }
        AddFieldTokens(weights, root.ProductType?.Name, 2.5);
        foreach (var c in root.Collections)
        {
            AddFieldTokens(weights, c.Name, 2.5);
        }
        AddFieldTokens(weights, root.Description, 1.0);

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
                AddFieldTokens(weights, tr.RootName, 5.0);
                AddFieldTokens(weights, tr.Description, 1.0);
            }
        }

        var filterEntries = root.Products
            .SelectMany(p => p.Filters)
            .DistinctBy(f => f.Id)
            .Select(f => (f.Id, f.Name ?? string.Empty, f.ProductFilterGroupId, f.ParentGroup?.Name ?? "Filter"))
            .ToList();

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
            TermWeights = weights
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

    private static void AddFieldTokens(Dictionary<string, double> weights, string? text, double boost)
    {
        foreach (var token in Tokenize(text))
        {
            weights[token] = weights.TryGetValue(token, out var existing) ? existing + boost : boost;
        }
    }

    private static List<string> Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return TokenRegex()
            .Matches(text.ToLowerInvariant())
            .Select(m => m.Value)
            .Where(t => t.Length > 0)
            .ToList();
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

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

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
    }
}
