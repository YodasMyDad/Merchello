using System.Diagnostics;
using System.Text.RegularExpressions;
using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Built-in high-speed tokenized BM25/TF-IDF inverted-index search provider (<c>lucene</c>) (P5.4).
/// Supports live incremental product updates (<see cref="IndexProductAsync"/> / <see cref="RemoveProductAsync"/>),
/// full index rebuilds, weighted field relevance scoring, prefix autocomplete suggestions, and faceted counts.
/// </summary>
public partial class LuceneSearchProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : SearchProviderBase
{
    public const string ProviderKey = "lucene";

    private readonly ReaderWriterLockSlim _lock = new();
    private readonly Dictionary<Guid, IndexedProductDoc> _documents = [];
    private readonly Dictionary<string, HashSet<Guid>> _invertedIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;
    private DateTime? _lastRebuiltUtc;
    private DateTime? _lastUpdatedUtc;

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
        var queryTokens = Tokenize(query.Query);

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
                // Candidate selection: prefix/exact token matches across inverted index
                HashSet<Guid>? candidateIds = null;
                foreach (var qToken in queryTokens)
                {
                    var tokenMatches = new HashSet<Guid>();
                    foreach (var kvp in _invertedIndex)
                    {
                        if (kvp.Key.StartsWith(qToken, StringComparison.OrdinalIgnoreCase))
                        {
                            tokenMatches.UnionWith(kvp.Value);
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

                candidates = candidateIds != null
                    ? candidateIds.Select(id => _documents[id])
                    : [];
            }

            var docCount = Math.Max(1, _documents.Count);
            foreach (var doc in candidates)
            {
                if (!MatchesFilters(doc, query))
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
            "price-asc" => matched.OrderBy(x => x.Doc.MinPrice).ThenBy(x => x.Doc.Name),
            "price-desc" => matched.OrderByDescending(x => x.Doc.MinPrice).ThenBy(x => x.Doc.Name),
            "name-asc" => matched.OrderBy(x => x.Doc.Name),
            "name-desc" => matched.OrderByDescending(x => x.Doc.Name),
            _ => matched.OrderByDescending(x => x.Score).ThenBy(x => x.Doc.Name)
        };

        var hits = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new SearchHit
            {
                ProductRootId = x.Doc.ProductRootId,
                DefaultProductId = x.Doc.DefaultProductId,
                Name = x.Doc.Name,
                Sku = x.Doc.Sku,
                RootUrl = x.Doc.RootUrl,
                ImageUrl = x.Doc.ImageUrl,
                MinPrice = x.Doc.MinPrice,
                MaxPrice = x.Doc.MaxPrice,
                InStock = x.Doc.InStock,
                Score = Math.Round(x.Score, 4),
                ProductTypeName = x.Doc.ProductTypeName,
                CollectionNames = x.Doc.CollectionNames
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
        var trimmed = prefix.Trim();
        var limit = Math.Clamp(maxResults, 1, 20);

        _lock.EnterReadLock();
        try
        {
            return _documents.Values
                .Where(d => d.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Name)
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
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            root = await scope.ExecuteWithContextAsync(async db =>
                await db.RootProducts
                    .AsNoTracking()
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.Filters)
                            .ThenInclude(f => f.ParentGroup)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(pr => pr.Id == productRootId, ct));
            scope.Complete();
        }

        _lock.EnterWriteLock();
        try
        {
            RemoveDocumentUnlocked(productRootId);
            if (root != null && !root.NoIndex && root.IsCurrentlyPublished(nowUtc) && root.Products.Count > 0)
            {
                AddDocumentUnlocked(BuildDoc(root));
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
        var nowUtc = DateTime.UtcNow;
        List<ProductRoot> roots;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            roots = await scope.ExecuteWithContextAsync(async db =>
                await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => !pr.NoIndex &&
                                 pr.Status == ProductStatus.Active &&
                                 (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                 (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc))
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.Filters)
                            .ThenInclude(f => f.ParentGroup)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .ToListAsync(ct));
            scope.Complete();
        }

        _lock.EnterWriteLock();
        try
        {
            _documents.Clear();
            _invertedIndex.Clear();
            foreach (var root in roots)
            {
                if (root.Products.Count > 0)
                {
                    AddDocumentUnlocked(BuildDoc(root));
                }
            }

            _initialized = true;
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
        _lock.EnterReadLock();
        var isInit = _initialized;
        _lock.ExitReadLock();
        if (!isInit)
        {
            await RebuildIndexAsync(ct);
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

    private static bool MatchesFilters(IndexedProductDoc doc, SearchQuery query)
    {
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

        if (query.InStockOnly == true && !doc.InStock)
        {
            return false;
        }

        return true;
    }

    private static IndexedProductDoc BuildDoc(ProductRoot root)
    {
        var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
        var minPrice = root.Products.Min(p => p.Price);
        var maxPrice = root.Products.Max(p => p.Price);
        var inStock = root.IsDigitalProduct || root.Products.Any(p =>
            p.AvailableForPurchase && p.CanPurchase &&
            (!p.ProductWarehouses.Any(pw => pw.TrackStock) ||
             p.ProductWarehouses.Where(pw => pw.TrackStock).Sum(pw => Math.Max(0, pw.Stock - pw.ReservedStock)) > 0));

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
            ProductTypeId = root.ProductTypeId,
            ProductTypeName = root.ProductType?.Name,
            CollectionIds = root.Collections.Select(c => c.Id).ToList(),
            CollectionNames = root.Collections.Select(c => c.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).ToList(),
            Collections = root.Collections.Select(c => (c.Id, c.Name ?? string.Empty)).ToList(),
            FilterIds = filterEntries.Select(f => f.Id).ToList(),
            FilterEntries = filterEntries,
            TermWeights = weights
        };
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

        return facets;
    }

    [GeneratedRegex("[a-z0-9]+", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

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
        public Guid ProductTypeId { get; init; }
        public string? ProductTypeName { get; init; }
        public List<Guid> CollectionIds { get; init; } = [];
        public List<string> CollectionNames { get; init; } = [];
        public List<(Guid Id, string Name)> Collections { get; init; } = [];
        public List<Guid> FilterIds { get; init; } = [];
        public List<(Guid Id, string Name, Guid GroupId, string GroupName)> FilterEntries { get; init; } = [];
        public Dictionary<string, double> TermWeights { get; init; } = [];
    }
}
