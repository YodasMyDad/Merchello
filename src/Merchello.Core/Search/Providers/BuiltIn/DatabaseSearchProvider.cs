using System.Diagnostics;
using Merchello.Core.Data;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Built-in zero-infrastructure SQLite / SQL Server search provider (<c>database</c>) (P5.4 / Phase 13).
/// Respects <see cref="ProductRoot.Status"/>, scheduling windows, and <see cref="ProductRoot.NoIndex"/>.
/// Supports stop-word stripping, plural/inflection stemming, fuzzy typo fallback, unbounded chunked scoring
/// (zero alphabetical truncation), and full merchandising sorts (<c>bestselling</c>, <c>newest</c>,
/// <c>featured</c>, <c>rating</c>) while staying 100% SQLite-compatible (zero <c>ef_min</c>/<c>ef_max</c>).
/// </summary>
public class DatabaseSearchProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloMultiStoreService? multiStoreService = null) : SearchProviderBase
{
    public const string ProviderKey = "database";
    private const int SqlChunkSize = 500;
    private const int MaxFuzzyFallbackCandidates = 1_500;
    private const int MaxFuzzyQueryTokens = 6;
    private const int MaxFuzzyTokenLength = 32;

    public override SearchProviderMetadata Metadata { get; } = new(
        Key: ProviderKey,
        DisplayName: "Database Search",
        Description: "Built-in SQLite and SQL Server full-text and faceted product search with zero external infrastructure.",
        Icon: "icon-server-alt",
        SupportsFacets: true,
        SupportsSuggestions: true,
        SupportsIncrementalIndexing: false);

    public override async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var nowUtc = DateTime.UtcNow;
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        HashSet<Guid>? allowedProductIds = null;
        HashSet<Guid>? allowedWarehouseIds = null;
        if (multiStoreService != null && query.StoreId.HasValue && query.StoreId.Value != Guid.Empty)
        {
            var productTask = multiStoreService.GetAllowedProductRootIdsAsync(query.StoreId.Value, ct);
            allowedProductIds = productTask != null ? await productTask : null;
            if (allowedProductIds is { Count: 0 })
            {
                sw.Stop();
                return EmptyResult(page, pageSize, sw.ElapsedMilliseconds);
            }

            var warehouseTask = multiStoreService.GetAllowedWarehouseIdsAsync(query.StoreId.Value, ct);
            allowedWarehouseIds = warehouseTask != null ? await warehouseTask : null;
        }

        var rawTerm = query.Query?.Trim();
        var hasRawQuery = !string.IsNullOrWhiteSpace(rawTerm);
        var analyzedTokens = SearchTextAnalyzer.AnalyzeQuery(rawTerm, query.Culture);

        // Non-empty query containing only punctuation/unindexable characters must return 0 hits, never the full catalog
        if (hasRawQuery && analyzedTokens.Count == 0)
        {
            sw.Stop();
            return EmptyResult(page, pageSize, sw.ElapsedMilliseconds);
        }

        var normalizedCulture = string.IsNullOrWhiteSpace(query.Culture) ? null : query.Culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];
        var normalizedSort = SearchSortOptions.Normalize(query.SortBy);

        var isPriceSort = normalizedSort is SearchSortOptions.PriceAsc or SearchSortOptions.PriceDesc;
        var isNameSort = normalizedSort is SearchSortOptions.NameAsc or SearchSortOptions.NameDesc;
        var isBestSellingSort = normalizedSort == SearchSortOptions.BestSelling;
        var isDateSort = normalizedSort is SearchSortOptions.Newest or SearchSortOptions.Oldest;
        var isFeaturedSort = normalizedSort == SearchSortOptions.Featured;
        var isRatingSort = normalizedSort == SearchSortOptions.Rating;
        var primaryCollectionId = query.CollectionIds is { Count: > 0 } ? query.CollectionIds[0] : (Guid?)null;

        int totalCount;
        List<Guid> pageRootIds;
        List<ProductRoot> pageRoots;
        Dictionary<Guid, ProductRootTranslation> translationsByRoot;
        Dictionary<Guid, double> scoresByRoot;
        Dictionary<Guid, SearchProductMetricsHelper.RatingSummary> pageRatings;
        List<SearchFacetGroup> facets;
        Dictionary<Guid, HashSet<Guid>> explodedBundleInStockWarehouses;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (totalCount, pageRootIds, pageRoots, translationsByRoot, scoresByRoot, pageRatings, facets, explodedBundleInStockWarehouses) =
                await scope.ExecuteWithContextAsync(async db =>
                {
                    var bundleInStockWarehouses = await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(
                        db,
                        targetBundleProductIds: null,
                        ct);

                    var inStockExplodedBundleIds = new HashSet<Guid>();
                    foreach (var (bundleProductId, whIds) in bundleInStockWarehouses)
                    {
                        if (whIds.Contains(SearchBundleAvailabilityHelper.DigitalOnlyBundleSentinel) ||
                            (allowedWarehouseIds == null
                                ? whIds.Count > 0
                                : allowedWarehouseIds.Count > 0 && whIds.Overlaps(allowedWarehouseIds)))
                        {
                            inStockExplodedBundleIds.Add(bundleProductId);
                        }
                    }

                    var baseFilteredQuery = BuildBaseFilteredRootsQuery(
                        db, query, allowedProductIds, allowedWarehouseIds, inStockExplodedBundleIds, nowUtc);

                    var q = analyzedTokens.Count > 0
                        ? ApplyTextFilter(db, baseFilteredQuery, analyzedTokens, normalizedCulture, neutralCulture)
                        : baseFilteredQuery;

                    var matchedTotal = await q.CountAsync(ct);
                    var usedFuzzyFallback = false;
                    List<Guid> allCandidateIds;

                    if (matchedTotal == 0)
                    {
                        if (analyzedTokens.Count > 0 &&
                            analyzedTokens.Count <= MaxFuzzyQueryTokens &&
                            analyzedTokens.Any(t => t.MaxFuzzyDistance > 0 && t.Raw.Length <= MaxFuzzyTokenLength))
                        {
                            // Bounded fuzzy typo fallback over the non-text-filtered candidate pool
                            usedFuzzyFallback = true;
                            allCandidateIds = await baseFilteredQuery
                                .OrderBy(pr => pr.Id)
                                .Select(pr => pr.Id)
                                .Take(MaxFuzzyFallbackCandidates)
                                .ToListAsync(ct);

                            if (allCandidateIds.Count == 0)
                            {
                                return EmptyScopeResult(bundleInStockWarehouses);
                            }
                        }
                        else
                        {
                            return EmptyScopeResult(bundleInStockWarehouses);
                        }
                    }
                    else
                    {
                        allCandidateIds = [];
                    }

                    var winningScores = new Dictionary<Guid, double>();
                    List<Guid> winningIds;
                    List<SearchFacetGroup> computedFacets;

                    // Path 1: Pure SQL paging when sorting by non-localized name or blank-query default relevance (zero text tokens).
                    var canPageInSql = !usedFuzzyFallback &&
                        normalizedCulture == null &&
                        analyzedTokens.Count == 0 &&
                        (isNameSort || normalizedSort == SearchSortOptions.Relevance);

                    if (canPageInSql)
                    {
                        computedFacets = query.IncludeFacets
                            ? await BuildFacetsFromQueryAsync(db, q, ct)
                            : [];

                        var orderedSql = normalizedSort == SearchSortOptions.NameDesc
                            ? q.OrderByDescending(pr => (pr.RootName ?? string.Empty).ToLower())
                                .ThenByDescending(pr => pr.RootName ?? string.Empty)
                                .ThenBy(pr => pr.Id)
                            : q.OrderBy(pr => (pr.RootName ?? string.Empty).ToLower())
                                .ThenBy(pr => pr.RootName ?? string.Empty)
                                .ThenBy(pr => pr.Id);

                        winningIds = await orderedSql
                            .Skip((page - 1) * pageSize)
                            .Take(pageSize)
                            .Select(pr => pr.Id)
                            .ToListAsync(ct);
                    }
                    else
                    {
                        // Path 2: Unbounded chunked scoring & merchandising sort over ALL SQL-filtered candidates
                        // (zero alphabetical MaxScoredCandidates truncation; chunked at 500 IDs for SQLite/SQL Server safety).
                        if (!usedFuzzyFallback)
                        {
                            allCandidateIds = await q
                                .OrderBy(pr => pr.Id)
                                .Select(pr => pr.Id)
                                .ToListAsync(ct);
                        }

                        var scoredCandidates = await ScoreCandidatesInChunksAsync(
                            db,
                            allCandidateIds,
                            analyzedTokens,
                            normalizedCulture,
                            neutralCulture,
                            needPrice: isPriceSort,
                            needDate: isDateSort,
                            allowFuzzyMatch: usedFuzzyFallback,
                            ct);

                        if (scoredCandidates.Count == 0)
                        {
                            return EmptyScopeResult(bundleInStockWarehouses);
                        }

                        matchedTotal = scoredCandidates.Count;
                        var matchedIds = scoredCandidates.Select(c => c.RootId).ToList();

                        computedFacets = query.IncludeFacets
                            ? (usedFuzzyFallback
                                ? await BuildFacetsFromRootIdsAsync(db, matchedIds, ct)
                                : await BuildFacetsFromQueryAsync(db, q, ct))
                            : [];

                        Dictionary<Guid, int> salesByRoot = isBestSellingSort
                            ? await SearchProductMetricsHelper.LoadSalesQuantityByRootAsync(db, matchedIds, query.StoreId, ct)
                            : [];

                        Dictionary<Guid, int> featuredByRoot = isFeaturedSort
                            ? await SearchProductMetricsHelper.LoadFeaturedSortOrderByRootAsync(db, matchedIds, primaryCollectionId, ct)
                            : [];

                        Dictionary<Guid, SearchProductMetricsHelper.RatingSummary> ratingsByRoot = isRatingSort
                            ? await SearchProductMetricsHelper.LoadApprovedRatingsByRootAsync(db, matchedIds, query.StoreId, ct)
                            : [];

                        var orderedScored = OrderCandidates(
                            scoredCandidates,
                            normalizedSort,
                            salesByRoot,
                            featuredByRoot,
                            ratingsByRoot);

                        var skip = (page - 1) * pageSize;
                        if (skip >= orderedScored.Count)
                        {
                            winningIds = [];
                        }
                        else
                        {
                            var slice = orderedScored.GetRange(skip, Math.Min(pageSize, orderedScored.Count - skip));
                            winningIds = new List<Guid>(slice.Count);
                            foreach (var item in slice)
                            {
                                winningIds.Add(item.RootId);
                                winningScores[item.RootId] = item.Score;
                            }
                        }
                    }

                    var (hydratedRoots, trMap) = await HydrateSearchRootsAsync(
                        db, winningIds, normalizedCulture, neutralCulture, ct);

                    var hydratedRatings = winningIds.Count > 0
                        ? await SearchProductMetricsHelper.LoadApprovedRatingsByRootAsync(db, winningIds, query.StoreId, ct)
                        : [];

                    return (matchedTotal, winningIds, hydratedRoots, trMap, winningScores, hydratedRatings, computedFacets, bundleInStockWarehouses);
                });
            scope.Complete();
        }

        var rootsById = pageRoots.ToDictionary(r => r.Id);
        var pageHits = new List<SearchHit>(pageRootIds.Count);
        foreach (var rootId in pageRootIds)
        {
            if (!rootsById.TryGetValue(rootId, out var root) || root.Products.Count == 0)
            {
                continue;
            }

            translationsByRoot.TryGetValue(root.Id, out var translation);
            var saleNowUtc = DateTime.UtcNow;
            var minPrice = root.Products.Min(p => p.GetEffectiveSalePricing(saleNowUtc).EffectivePrice);
            var maxPrice = root.Products.Max(p => p.GetEffectiveSalePricing(saleNowUtc).EffectivePrice);
            var inStock = SearchBundleAvailabilityHelper.IsRootInStock(
                root,
                allowedWarehouseIds,
                explodedBundleInStockWarehouses);

            if (!scoresByRoot.TryGetValue(root.Id, out var score))
            {
                score = analyzedTokens.Count == 0 ? 1.0 : ComputeMatchScore(root, translation, analyzedTokens, allowFuzzy: true);
            }

            var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
            var imageUrl = defaultVariant.Images.FirstOrDefault() ?? root.RootImages.FirstOrDefault();
            var hasRating = pageRatings.TryGetValue(root.Id, out var ratingSummary) && ratingSummary.ReviewCount > 0;

            pageHits.Add(new SearchHit
            {
                ProductRootId = root.Id,
                DefaultProductId = defaultVariant.Id,
                Name = !string.IsNullOrWhiteSpace(translation?.RootName)
                    ? translation.RootName
                    : (root.RootName ?? defaultVariant.Name ?? string.Empty),
                Sku = defaultVariant.Sku,
                RootUrl = !string.IsNullOrWhiteSpace(translation?.RootUrl)
                    ? translation.RootUrl
                    : root.RootUrl,
                ImageUrl = imageUrl,
                MinPrice = minPrice,
                MaxPrice = maxPrice,
                InStock = inStock,
                Score = Math.Round(score, 4),
                ProductTypeName = root.ProductType?.Name,
                CollectionNames = root.Collections.Select(c => c.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).ToList(),
                AverageRating = hasRating ? ratingSummary.AverageRating : null,
                ReviewCount = hasRating ? ratingSummary.ReviewCount : 0
            });
        }

        sw.Stop();
        return new SearchResult
        {
            ProviderKey = ProviderKey,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            DurationMs = sw.ElapsedMilliseconds,
            Hits = pageHits,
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

        HashSet<Guid>? allowedProductIds = null;
        if (multiStoreService != null && storeId.HasValue && storeId.Value != Guid.Empty)
        {
            allowedProductIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeId.Value, ct);
            if (allowedProductIds is { Count: 0 })
            {
                return [];
            }
        }

        var normalized = prefix.Trim().ToLowerInvariant();
        var analyzed = SearchTextAnalyzer.AnalyzeQuery(prefix, culture);
        var stemmedPrefix = analyzed.Count == 1 && analyzed[0].Stem.Length >= 3 ? analyzed[0].Stem : null;
        var limit = Math.Clamp(maxResults, 1, 20);
        var nowUtc = DateTime.UtcNow;
        var normalizedCulture = string.IsNullOrWhiteSpace(culture) ? null : culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];

        using var scope = efCoreScopeProvider.CreateScope();
        var names = await scope.ExecuteWithContextAsync(async db =>
        {
            var baseQuery = db.RootProducts
                .AsNoTracking()
                .Where(pr => !pr.NoIndex &&
                             pr.Status == ProductStatus.Active &&
                             (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                             (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc) &&
                             pr.Products.Any());

            if (allowedProductIds != null)
            {
                if (allowedProductIds.Count <= SqlChunkSize || !storeId.HasValue || storeId.Value == Guid.Empty)
                {
                    var allowedList = allowedProductIds.ToList();
                    baseQuery = baseQuery.Where(pr => allowedList.Contains(pr.Id));
                }
                else
                {
                    var activeStoreId = storeId.Value;
                    baseQuery = baseQuery.Where(pr =>
                        db.MerchelloStoreProducts.Any(sp => sp.StoreId == activeStoreId && sp.ProductRootId == pr.Id));
                }
            }

            var rootMatches = await baseQuery
                .Where(pr => pr.RootName != null &&
                             (pr.RootName.ToLower().Contains(normalized) ||
                              (stemmedPrefix != null && pr.RootName.ToLower().Contains(stemmedPrefix))))
                .Select(pr => new { pr.Id, Name = pr.RootName! })
                .Take(limit * 3)
                .ToListAsync(ct);

            var displayByRootId = new Dictionary<Guid, string>(rootMatches.Count);
            foreach (var r in rootMatches)
            {
                displayByRootId[r.Id] = r.Name;
            }

            if (!string.IsNullOrWhiteSpace(normalizedCulture))
            {
                var neutral = neutralCulture!;
                var neutralPrefix = neutral + "-";

                // 1. Load translations whose localized name directly matches the prefix
                var trMatches = await db.ProductRootTranslations
                    .AsNoTracking()
                    .Where(t =>
                        t.RootName != null &&
                        (t.RootName.ToLower().Contains(normalized) ||
                         (stemmedPrefix != null && t.RootName.ToLower().Contains(stemmedPrefix))) &&
                        (t.Culture == normalizedCulture ||
                         t.Culture == neutral ||
                         t.Culture.StartsWith(neutralPrefix)))
                    .Join(baseQuery, t => t.ProductRootId, pr => pr.Id, (t, _) => new { t.ProductRootId, t.Culture, Name = t.RootName! })
                    .Take(limit * 3)
                    .ToListAsync(ct);

                foreach (var group in trMatches.GroupBy(t => t.ProductRootId))
                {
                    var chosen = group.FirstOrDefault(t =>
                            string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                        ?? group.FirstOrDefault(t =>
                            string.Equals(t.Culture, neutral, StringComparison.OrdinalIgnoreCase))
                        ?? group.First();
                    displayByRootId[group.Key] = chosen.Name;
                }

                // 2. For roots matched by default English name, prefer their localized name if translated
                var defaultMatchedRootIds = rootMatches
                    .Select(r => r.Id)
                    .Where(id => !trMatches.Any(tm => tm.ProductRootId == id))
                    .Distinct()
                    .ToList();

                if (defaultMatchedRootIds.Count > 0)
                {
                    var localizedOverrides = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t =>
                            defaultMatchedRootIds.Contains(t.ProductRootId) &&
                            t.RootName != null &&
                            t.RootName != string.Empty &&
                            (t.Culture == normalizedCulture ||
                             t.Culture == neutral ||
                             t.Culture.StartsWith(neutralPrefix)))
                        .Select(t => new { t.ProductRootId, t.Culture, Name = t.RootName! })
                        .ToListAsync(ct);

                    foreach (var group in localizedOverrides.GroupBy(t => t.ProductRootId))
                    {
                        var chosen = group.FirstOrDefault(t =>
                                string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                            ?? group.FirstOrDefault(t =>
                                string.Equals(t.Culture, neutral, StringComparison.OrdinalIgnoreCase))
                            ?? group.First();
                        if (!string.IsNullOrWhiteSpace(chosen.Name))
                        {
                            displayByRootId[group.Key] = chosen.Name;
                        }
                    }
                }
            }

            return displayByRootId.Values.ToList();
        });
        scope.Complete();

        return names
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(n => n.StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase))
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    public override async Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default)
    {
        var nowUtc = DateTime.UtcNow;
        int count;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            count = await scope.ExecuteWithContextAsync(async db =>
                await db.RootProducts
                    .AsNoTracking()
                    .CountAsync(pr => !pr.NoIndex &&
                                      pr.Status == ProductStatus.Active &&
                                      (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                      (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc), ct));
            scope.Complete();
        }

        return new SearchIndexStats
        {
            ProviderKey = ProviderKey,
            IndexedDocumentCount = count,
            LastUpdatedUtc = DateTime.UtcNow,
            IsHealthy = true,
            StatusMessage = "Live database queries active"
        };
    }

    private static SearchResult EmptyResult(int page, int pageSize, long durationMs) =>
        new()
        {
            ProviderKey = ProviderKey,
            TotalCount = 0,
            Page = page,
            PageSize = pageSize,
            DurationMs = durationMs,
            Hits = [],
            Facets = []
        };

    private static (
        int TotalCount,
        List<Guid> PageRootIds,
        List<ProductRoot> PageRoots,
        Dictionary<Guid, ProductRootTranslation> TranslationsByRoot,
        Dictionary<Guid, double> ScoresByRoot,
        Dictionary<Guid, SearchProductMetricsHelper.RatingSummary> PageRatings,
        List<SearchFacetGroup> Facets,
        Dictionary<Guid, HashSet<Guid>> ExplodedBundleWarehouses) EmptyScopeResult(
            Dictionary<Guid, HashSet<Guid>> explodedBundleWarehouses) =>
        (0, [], [], [], [], [], [], explodedBundleWarehouses);

    private static IQueryable<ProductRoot> BuildBaseFilteredRootsQuery(
        MerchelloDbContext db,
        SearchQuery query,
        HashSet<Guid>? allowedProductIds,
        HashSet<Guid>? allowedWarehouseIds,
        HashSet<Guid> inStockExplodedBundleIds,
        DateTime nowUtc)
    {
        IQueryable<ProductRoot> q = db.RootProducts
            .AsNoTracking()
            .Where(pr => !pr.NoIndex &&
                         pr.Status == ProductStatus.Active &&
                         (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                         (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc) &&
                         pr.Products.Any());

        if (allowedProductIds != null)
        {
            if (allowedProductIds.Count <= SqlChunkSize || !query.StoreId.HasValue || query.StoreId.Value == Guid.Empty)
            {
                var allowedList = allowedProductIds.ToList();
                q = q.Where(pr => allowedList.Contains(pr.Id));
            }
            else
            {
                var activeStoreId = query.StoreId.Value;
                q = q.Where(pr =>
                    db.MerchelloStoreProducts.Any(sp => sp.StoreId == activeStoreId && sp.ProductRootId == pr.Id));
            }
        }

        if (query.ProductTypeIds is { Count: > 0 } typeIds)
        {
            q = q.Where(pr => typeIds.Contains(pr.ProductTypeId));
        }

        if (query.CollectionIds is { Count: > 0 } collIds)
        {
            q = q.Where(pr => pr.Collections.Any(c => collIds.Contains(c.Id)));
        }

        if (query.FilterIds is { Count: > 0 } filterIds)
        {
            q = q.Where(pr => pr.Products.Any(p => p.Filters.Any(f => filterIds.Contains(f.Id))));
        }

        if (query.InStockOnly == true)
        {
            var bundleIdList = inStockExplodedBundleIds.ToList();
            if (allowedWarehouseIds == null)
            {
                q = q.Where(pr =>
                    pr.IsDigitalProduct ||
                    pr.Products.Any(p =>
                        p.AvailableForPurchase && p.CanPurchase &&
                        ((p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                            ? bundleIdList.Contains(p.Id)
                            : (!p.ProductWarehouses.Any() ||
                               p.ProductWarehouses.Any(pw => !pw.TrackStock || pw.Stock > pw.ReservedStock) ||
                               pr.ProductRootWarehouses.Any(prw => !p.ProductWarehouses.Any(pw => pw.WarehouseId == prw.WarehouseId))))));
            }
            else if (allowedWarehouseIds.Count == 0)
            {
                q = q.Where(pr => pr.IsDigitalProduct);
            }
            else
            {
                var allowedWarehouseList = allowedWarehouseIds.ToList();
                q = q.Where(pr =>
                    pr.IsDigitalProduct ||
                    pr.Products.Any(p =>
                        p.AvailableForPurchase && p.CanPurchase &&
                        ((p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                            ? bundleIdList.Contains(p.Id)
                            : (p.ProductWarehouses.Any(pw =>
                                   allowedWarehouseList.Contains(pw.WarehouseId) &&
                                   (!pw.TrackStock || pw.Stock > pw.ReservedStock)) ||
                               pr.ProductRootWarehouses.Any(prw =>
                                   allowedWarehouseList.Contains(prw.WarehouseId) &&
                                   !p.ProductWarehouses.Any(pw => pw.WarehouseId == prw.WarehouseId))))));
            }
        }

        if (query.MinPrice.HasValue)
        {
            var saleNow = DateTime.UtcNow;
            if (db.Database.IsSqlite())
            {
                var minPriceDouble = (double)query.MinPrice.Value;
                q = q.Where(pr => pr.Products.Any(p =>
                    (p.OnSale && p.PreviousPrice != null && (double)p.PreviousPrice.Value > (double)p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                        ? (double)p.PreviousPrice.Value
                        : (double)p.Price) >= minPriceDouble));
            }
            else
            {
                var minPrice = query.MinPrice.Value;
                q = q.Where(pr => pr.Products.Any(p =>
                    (p.OnSale && p.PreviousPrice != null && p.PreviousPrice.Value > p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                        ? p.PreviousPrice.Value
                        : p.Price) >= minPrice));
            }
        }

        if (query.MaxPrice.HasValue)
        {
            var saleNow = DateTime.UtcNow;
            if (db.Database.IsSqlite())
            {
                var maxPriceDouble = (double)query.MaxPrice.Value;
                q = q.Where(pr => pr.Products.Any(p =>
                    (p.OnSale && p.PreviousPrice != null && (double)p.PreviousPrice.Value > (double)p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                        ? (double)p.PreviousPrice.Value
                        : (double)p.Price) <= maxPriceDouble));
            }
            else
            {
                var maxPrice = query.MaxPrice.Value;
                q = q.Where(pr => pr.Products.Any(p =>
                    (p.OnSale && p.PreviousPrice != null && p.PreviousPrice.Value > p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc > saleNow) || (p.SaleEndUtc != null && p.SaleEndUtc < saleNow))
                        ? p.PreviousPrice.Value
                        : p.Price) <= maxPrice));
            }
        }

        return q;
    }

    private static IQueryable<ProductRoot> ApplyTextFilter(
        MerchelloDbContext db,
        IQueryable<ProductRoot> q,
        List<SearchTextAnalyzer.AnalyzedQueryToken> tokens,
        string? normalizedCulture,
        string? neutralCulture)
    {
        foreach (var token in tokens)
        {
            var variants = SearchTextAnalyzer.GetSqlSearchVariants(token);
            var v0 = variants[0];
            var v1 = variants.Count > 1 ? variants[1] : v0;
            var v2 = variants.Count > 2 ? variants[2] : v0;
            var v3 = variants.Count > 3 ? variants[3] : v0;
            var v4 = variants.Count > 4 ? variants[4] : v0;

            if (!string.IsNullOrWhiteSpace(normalizedCulture))
            {
                var neutral = neutralCulture!;
                var neutralPrefix = neutral + "-";
                q = q.Where(pr =>
                    (pr.RootName != null && (pr.RootName.ToLower().Contains(v0) || pr.RootName.ToLower().Contains(v1) || pr.RootName.ToLower().Contains(v2) || pr.RootName.ToLower().Contains(v3) || pr.RootName.ToLower().Contains(v4))) ||
                    (pr.Description != null && (pr.Description.ToLower().Contains(v0) || pr.Description.ToLower().Contains(v1) || pr.Description.ToLower().Contains(v2) || pr.Description.ToLower().Contains(v3) || pr.Description.ToLower().Contains(v4))) ||
                    (pr.Vendor != null && (pr.Vendor.ToLower().Contains(v0) || pr.Vendor.ToLower().Contains(v1) || pr.Vendor.ToLower().Contains(v2) || pr.Vendor.ToLower().Contains(v3) || pr.Vendor.ToLower().Contains(v4))) ||
                    (pr.ProductType != null && pr.ProductType.Name != null && (pr.ProductType.Name.ToLower().Contains(v0) || pr.ProductType.Name.ToLower().Contains(v1) || pr.ProductType.Name.ToLower().Contains(v2) || pr.ProductType.Name.ToLower().Contains(v3) || pr.ProductType.Name.ToLower().Contains(v4))) ||
                    pr.Collections.Any(c => c.Name != null && (c.Name.ToLower().Contains(v0) || c.Name.ToLower().Contains(v1) || c.Name.ToLower().Contains(v2) || c.Name.ToLower().Contains(v3) || c.Name.ToLower().Contains(v4))) ||
                    pr.ProductRootTags.Any(prt => prt.ProductTag != null && (prt.ProductTag.Name.ToLower().Contains(v0) || prt.ProductTag.Name.ToLower().Contains(v1) || prt.ProductTag.Name.ToLower().Contains(v2) || prt.ProductTag.Name.ToLower().Contains(v3) || prt.ProductTag.Name.ToLower().Contains(v4))) ||
                    pr.Products.Any(p =>
                        (p.Sku != null && (p.Sku.ToLower().Contains(v0) || p.Sku.ToLower().Contains(v1))) ||
                        (p.Name != null && (p.Name.ToLower().Contains(v0) || p.Name.ToLower().Contains(v1) || p.Name.ToLower().Contains(v2) || p.Name.ToLower().Contains(v3) || p.Name.ToLower().Contains(v4)))) ||
                    db.ProductRootTranslations.Any(t =>
                        t.ProductRootId == pr.Id &&
                        (t.Culture == normalizedCulture ||
                         t.Culture == neutral ||
                         t.Culture.StartsWith(neutralPrefix)) &&
                        ((t.RootName != null && (t.RootName.ToLower().Contains(v0) || t.RootName.ToLower().Contains(v1) || t.RootName.ToLower().Contains(v2) || t.RootName.ToLower().Contains(v3) || t.RootName.ToLower().Contains(v4))) ||
                         (t.Description != null && (t.Description.ToLower().Contains(v0) || t.Description.ToLower().Contains(v1) || t.Description.ToLower().Contains(v2) || t.Description.ToLower().Contains(v3) || t.Description.ToLower().Contains(v4))))));
            }
            else
            {
                q = q.Where(pr =>
                    (pr.RootName != null && (pr.RootName.ToLower().Contains(v0) || pr.RootName.ToLower().Contains(v1) || pr.RootName.ToLower().Contains(v2) || pr.RootName.ToLower().Contains(v3) || pr.RootName.ToLower().Contains(v4))) ||
                    (pr.Description != null && (pr.Description.ToLower().Contains(v0) || pr.Description.ToLower().Contains(v1) || pr.Description.ToLower().Contains(v2) || pr.Description.ToLower().Contains(v3) || pr.Description.ToLower().Contains(v4))) ||
                    (pr.Vendor != null && (pr.Vendor.ToLower().Contains(v0) || pr.Vendor.ToLower().Contains(v1) || pr.Vendor.ToLower().Contains(v2) || pr.Vendor.ToLower().Contains(v3) || pr.Vendor.ToLower().Contains(v4))) ||
                    (pr.ProductType != null && pr.ProductType.Name != null && (pr.ProductType.Name.ToLower().Contains(v0) || pr.ProductType.Name.ToLower().Contains(v1) || pr.ProductType.Name.ToLower().Contains(v2) || pr.ProductType.Name.ToLower().Contains(v3) || pr.ProductType.Name.ToLower().Contains(v4))) ||
                    pr.Collections.Any(c => c.Name != null && (c.Name.ToLower().Contains(v0) || c.Name.ToLower().Contains(v1) || c.Name.ToLower().Contains(v2) || c.Name.ToLower().Contains(v3) || c.Name.ToLower().Contains(v4))) ||
                    pr.ProductRootTags.Any(prt => prt.ProductTag != null && (prt.ProductTag.Name.ToLower().Contains(v0) || prt.ProductTag.Name.ToLower().Contains(v1) || prt.ProductTag.Name.ToLower().Contains(v2) || prt.ProductTag.Name.ToLower().Contains(v3) || prt.ProductTag.Name.ToLower().Contains(v4))) ||
                    pr.Products.Any(p =>
                        (p.Sku != null && (p.Sku.ToLower().Contains(v0) || p.Sku.ToLower().Contains(v1))) ||
                        (p.Name != null && (p.Name.ToLower().Contains(v0) || p.Name.ToLower().Contains(v1) || p.Name.ToLower().Contains(v2) || p.Name.ToLower().Contains(v3) || p.Name.ToLower().Contains(v4)))));
            }
        }

        return q;
    }

    private static async Task<List<ScoredCandidate>> ScoreCandidatesInChunksAsync(
        MerchelloDbContext db,
        List<Guid> allCandidateIds,
        List<SearchTextAnalyzer.AnalyzedQueryToken> analyzedTokens,
        string? normalizedCulture,
        string? neutralCulture,
        bool needPrice,
        bool needDate,
        bool allowFuzzyMatch,
        CancellationToken ct)
    {
        var results = new List<ScoredCandidate>(Math.Min(allCandidateIds.Count, 256));
        var hasText = analyzedTokens.Count > 0;

        foreach (var chunk in allCandidateIds.Chunk(SqlChunkSize))
        {
            var chunkIds = chunk.ToList();

            var rootStubs = hasText
                ? await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => chunkIds.Contains(pr.Id))
                    .Select(pr => new CandidateRootStub
                    {
                        Id = pr.Id,
                        RootName = pr.RootName,
                        // Skip loading/tokenizing heavy HTML Descriptions during broad fuzzy fallback scans
                        Description = allowFuzzyMatch ? null : pr.Description,
                        Vendor = pr.Vendor,
                        TypeName = pr.ProductType != null ? pr.ProductType.Name : null
                    })
                    .ToListAsync(ct)
                : await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => chunkIds.Contains(pr.Id))
                    .Select(pr => new CandidateRootStub
                    {
                        Id = pr.Id,
                        RootName = pr.RootName
                    })
                    .ToListAsync(ct);

            var varStubs = await db.Products
                .AsNoTracking()
                .Where(p => chunkIds.Contains(p.ProductRootId))
                .Select(p => new
                {
                    p.ProductRootId,
                    p.Sku,
                    p.Name,
                    p.Default,
                    p.Price,
                    p.OnSale,
                    p.PreviousPrice,
                    p.SaleStartUtc,
                    p.SaleEndUtc,
                    p.DateCreated
                })
                .ToListAsync(ct);

            var nowUtc = DateTime.UtcNow;
            var variantsByRoot = new Dictionary<Guid, List<(string? Sku, string? Name, bool IsDefault, decimal Price, DateTime DateCreated)>>(rootStubs.Count);
            foreach (var v in varStubs)
            {
                if (!variantsByRoot.TryGetValue(v.ProductRootId, out var list))
                {
                    list = [];
                    variantsByRoot[v.ProductRootId] = list;
                }

                var effectivePrice = ProductSalePricingExtensions.GetEffectiveSalePricing(
                    v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc, nowUtc).EffectivePrice;
                list.Add((v.Sku, v.Name, v.Default, effectivePrice, v.DateCreated));
            }

            var collectionsByRoot = new Dictionary<Guid, List<string>>();
            var tagsByRoot = new Dictionary<Guid, List<string>>();
            if (hasText)
            {
                var collStubs = await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => chunkIds.Contains(pr.Id))
                    .SelectMany(pr => pr.Collections, (pr, c) => new { RootId = pr.Id, c.Name })
                    .ToListAsync(ct);

                foreach (var c in collStubs)
                {
                    if (string.IsNullOrWhiteSpace(c.Name))
                    {
                        continue;
                    }

                    if (!collectionsByRoot.TryGetValue(c.RootId, out var list))
                    {
                        list = [];
                        collectionsByRoot[c.RootId] = list;
                    }

                    list.Add(c.Name);
                }

                var tagStubs = await db.ProductRootTags
                    .AsNoTracking()
                    .Where(prt => chunkIds.Contains(prt.ProductRootId) && prt.ProductTag != null)
                    .Select(prt => new { prt.ProductRootId, prt.ProductTag!.Name })
                    .ToListAsync(ct);

                foreach (var t in tagStubs)
                {
                    if (string.IsNullOrWhiteSpace(t.Name))
                    {
                        continue;
                    }

                    if (!tagsByRoot.TryGetValue(t.ProductRootId, out var list))
                    {
                        list = [];
                        tagsByRoot[t.ProductRootId] = list;
                    }

                    list.Add(t.Name);
                }
            }

            var trByRoot = new Dictionary<Guid, (string? RootName, string? Description)>();
            if (!string.IsNullOrWhiteSpace(normalizedCulture))
            {
                var neutral = neutralCulture!;
                var neutralPrefix = neutral + "-";
                var trStubs = await db.ProductRootTranslations
                    .AsNoTracking()
                    .Where(t => chunkIds.Contains(t.ProductRootId) &&
                                (t.Culture == normalizedCulture ||
                                 t.Culture == neutral ||
                                 t.Culture.StartsWith(neutralPrefix)))
                    .Select(t => new { t.ProductRootId, t.Culture, t.RootName, Description = allowFuzzyMatch ? null : t.Description })
                    .ToListAsync(ct);

                foreach (var group in trStubs.GroupBy(t => t.ProductRootId))
                {
                    var chosen = group.FirstOrDefault(t =>
                            string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                        ?? group.First();
                    trByRoot[group.Key] = (chosen.RootName, chosen.Description);
                }
            }

            foreach (var stub in rootStubs)
            {
                if (!variantsByRoot.TryGetValue(stub.Id, out var variants) || variants.Count == 0)
                {
                    continue;
                }

                trByRoot.TryGetValue(stub.Id, out var tr);
                double score = 1.0;
                if (hasText)
                {
                    collectionsByRoot.TryGetValue(stub.Id, out var collNames);
                    tagsByRoot.TryGetValue(stub.Id, out var tagNames);
                    score = ComputeMatchScore(
                        stub.RootName,
                        stub.Description,
                        stub.Vendor,
                        tr.RootName,
                        tr.Description,
                        variants.Select(v => v.Sku),
                        variants.Select(v => v.Name),
                        collNames ?? [],
                        tagNames ?? [],
                        stub.TypeName,
                        analyzedTokens,
                        allowFuzzyMatch);

                    if (score <= 0)
                    {
                        continue;
                    }
                }

                var minPrice = decimal.MaxValue;
                var minCreated = DateTime.MaxValue;
                string? defaultVariantName = null;
                foreach (var v in variants)
                {
                    if (needPrice && v.Price < minPrice) minPrice = v.Price;
                    if (needDate && v.DateCreated < minCreated) minCreated = v.DateCreated;
                    if (v.IsDefault) defaultVariantName = v.Name;
                }

                var displayName = !string.IsNullOrWhiteSpace(tr.RootName)
                    ? tr.RootName
                    : (stub.RootName ?? defaultVariantName ?? variants[0].Name ?? string.Empty);

                results.Add(new ScoredCandidate(
                    stub.Id,
                    displayName,
                    score,
                    needPrice ? minPrice : 0m,
                    needDate ? minCreated : DateTime.MinValue));
            }
        }

        return results;
    }

    private static List<ScoredCandidate> OrderCandidates(
        List<ScoredCandidate> candidates,
        string normalizedSort,
        Dictionary<Guid, int> salesByRoot,
        Dictionary<Guid, int> featuredByRoot,
        Dictionary<Guid, SearchProductMetricsHelper.RatingSummary> ratingsByRoot)
    {
        return normalizedSort switch
        {
            SearchSortOptions.PriceAsc => candidates
                .OrderBy(x => x.MinPrice)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.PriceDesc => candidates
                .OrderByDescending(x => x.MinPrice)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.NameAsc => candidates
                .OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.NameDesc => candidates
                .OrderByDescending(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.BestSelling => candidates
                .OrderByDescending(x => salesByRoot.GetValueOrDefault(x.RootId, 0))
                .ThenByDescending(x => x.Score)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.Newest => candidates
                .OrderByDescending(x => x.DateCreated)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.Oldest => candidates
                .OrderBy(x => x.DateCreated)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.Featured => candidates
                .OrderBy(x => featuredByRoot.GetValueOrDefault(x.RootId, int.MaxValue))
                .ThenByDescending(x => x.Score)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            SearchSortOptions.Rating => candidates
                .OrderByDescending(x => ratingsByRoot.TryGetValue(x.RootId, out var r) ? r.AverageRating : 0d)
                .ThenByDescending(x => ratingsByRoot.TryGetValue(x.RootId, out var r) ? r.ReviewCount : 0)
                .ThenByDescending(x => x.Score)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList(),
            _ => candidates
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.RootId)
                .ToList()
        };
    }

    private static async Task<(List<ProductRoot> Roots, Dictionary<Guid, ProductRootTranslation> TranslationsByRoot)> HydrateSearchRootsAsync(
        MerchelloDbContext db,
        List<Guid> rootIds,
        string? normalizedCulture,
        string? neutralCulture,
        CancellationToken ct)
    {
        if (rootIds.Count == 0)
        {
            return ([], []);
        }

        var foundRoots = await db.RootProducts
            .AsNoTracking()
            .Where(pr => rootIds.Contains(pr.Id))
            .Include(pr => pr.ProductType)
            .Include(pr => pr.Collections)
            .Include(pr => pr.ProductRootTags)
                .ThenInclude(prt => prt.ProductTag)
            .Include(pr => pr.ProductRootWarehouses)
            .Include(pr => pr.Products)
                .ThenInclude(p => p.ProductWarehouses)
            .AsSplitQuery()
            .ToListAsync(ct);

        var trMap = new Dictionary<Guid, ProductRootTranslation>();
        if (!string.IsNullOrWhiteSpace(normalizedCulture) && foundRoots.Count > 0)
        {
            var neutral = neutralCulture!;
            var neutralPrefix = neutral + "-";
            var trRows = await db.ProductRootTranslations
                .AsNoTracking()
                .Where(t => rootIds.Contains(t.ProductRootId) &&
                            (t.Culture == normalizedCulture ||
                             t.Culture == neutral ||
                             t.Culture.StartsWith(neutralPrefix)))
                .ToListAsync(ct);

            foreach (var group in trRows.GroupBy(t => t.ProductRootId))
            {
                trMap[group.Key] = group.FirstOrDefault(t =>
                        string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                    ?? group.First();
            }
        }

        return (foundRoots, trMap);
    }

    private static async Task<List<SearchFacetGroup>> BuildFacetsFromQueryAsync(
        MerchelloDbContext db,
        IQueryable<ProductRoot> matchingRoots,
        CancellationToken ct)
    {
        var facets = new List<SearchFacetGroup>();
        var matchingRootIds = matchingRoots.Select(pr => pr.Id);

        // 1. Product Type facet (grouped SQL count)
        var typeCounts = await matchingRoots
            .GroupBy(pr => pr.ProductTypeId)
            .Select(g => new { ProductTypeId = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        if (typeCounts.Count > 0)
        {
            var typeIds = typeCounts.Select(x => x.ProductTypeId).ToList();
            var typeNames = await db.ProductTypes
                .AsNoTracking()
                .Where(pt => typeIds.Contains(pt.Id))
                .Select(pt => new { pt.Id, pt.Name })
                .ToDictionaryAsync(pt => pt.Id, pt => pt.Name ?? "Other", ct);

            var typeBuckets = typeCounts
                .Where(x => typeNames.ContainsKey(x.ProductTypeId))
                .Select(x => new SearchFacetValue
                {
                    Key = x.ProductTypeId.ToString(),
                    Label = typeNames[x.ProductTypeId],
                    Count = x.Count
                })
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Label)
                .ToList();

            if (typeBuckets.Count > 0)
            {
                facets.Add(new SearchFacetGroup
                {
                    Key = "productType",
                    Label = "Product Type",
                    Values = typeBuckets
                });
            }
        }

        // 2. Collection facet (narrow SQL count per collection)
        var collRows = await db.ProductCollections
            .AsNoTracking()
            .Where(c => c.Name != null && c.Name != string.Empty)
            .Select(c => new
            {
                c.Id,
                c.Name,
                Count = c.Products.Count(pr => matchingRootIds.Contains(pr.Id))
            })
            .ToListAsync(ct);

        var collectionBuckets = collRows
            .Where(x => x.Count > 0)
            .Select(x => new SearchFacetValue
            {
                Key = x.Id.ToString(),
                Label = x.Name!,
                Count = x.Count
            })
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Label)
            .ToList();

        if (collectionBuckets.Count > 0)
        {
            facets.Add(new SearchFacetGroup
            {
                Key = "collection",
                Label = "Collection",
                Values = collectionBuckets
            });
        }

        // 3. Filter facets (distinct matching root count per filter in SQL)
        var filterRows = await db.ProductFilters
            .AsNoTracking()
            .Where(f => f.ParentGroup != null)
            .Select(f => new
            {
                f.Id,
                f.Name,
                f.ProductFilterGroupId,
                GroupName = f.ParentGroup!.Name,
                Count = f.Products
                    .Where(p => matchingRootIds.Contains(p.ProductRootId))
                    .Select(p => p.ProductRootId)
                    .Distinct()
                    .Count()
            })
            .ToListAsync(ct);

        foreach (var fg in filterRows
            .Where(x => x.Count > 0)
            .GroupBy(f => (GroupId: f.ProductFilterGroupId, GroupName: f.GroupName ?? "Filter"))
            .OrderBy(g => g.Key.GroupName))
        {
            var values = fg
                .Select(f => new SearchFacetValue
                {
                    Key = f.Id.ToString(),
                    Label = f.Name ?? string.Empty,
                    Count = f.Count
                })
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

    private static async Task<List<SearchFacetGroup>> BuildFacetsFromRootIdsAsync(
        MerchelloDbContext db,
        List<Guid> matchedRootIds,
        CancellationToken ct)
    {
        if (matchedRootIds.Count == 0)
        {
            return [];
        }

        var typeCountMap = new Dictionary<Guid, int>();
        var collCountMap = new Dictionary<(Guid Id, string Name), int>();
        var filterRootSets = new Dictionary<(Guid Id, string Name, Guid GroupId, string GroupName), HashSet<Guid>>();

        foreach (var chunk in matchedRootIds.Chunk(SqlChunkSize))
        {
            var chunkIds = chunk.ToList();

            var rootTypes = await db.RootProducts
                .AsNoTracking()
                .Where(pr => chunkIds.Contains(pr.Id))
                .Select(pr => pr.ProductTypeId)
                .ToListAsync(ct);

            foreach (var typeId in rootTypes)
            {
                typeCountMap[typeId] = typeCountMap.GetValueOrDefault(typeId) + 1;
            }

            var collLinks = await db.RootProducts
                .AsNoTracking()
                .Where(pr => chunkIds.Contains(pr.Id))
                .SelectMany(pr => pr.Collections, (pr, c) => new { c.Id, c.Name })
                .ToListAsync(ct);

            foreach (var cl in collLinks)
            {
                if (string.IsNullOrWhiteSpace(cl.Name))
                {
                    continue;
                }

                var key = (cl.Id, cl.Name);
                collCountMap[key] = collCountMap.GetValueOrDefault(key) + 1;
            }

            var filterLinks = await db.Products
                .AsNoTracking()
                .Where(p => chunkIds.Contains(p.ProductRootId))
                .SelectMany(p => p.Filters, (p, f) => new
                {
                    p.ProductRootId,
                    f.Id,
                    f.Name,
                    f.ProductFilterGroupId,
                    GroupName = f.ParentGroup != null ? f.ParentGroup.Name : null
                })
                .ToListAsync(ct);

            foreach (var fl in filterLinks)
            {
                if (string.IsNullOrWhiteSpace(fl.Name))
                {
                    continue;
                }

                var key = (fl.Id, fl.Name, fl.ProductFilterGroupId, fl.GroupName ?? "Filter");
                if (!filterRootSets.TryGetValue(key, out var set))
                {
                    set = [];
                    filterRootSets[key] = set;
                }

                set.Add(fl.ProductRootId);
            }
        }

        var facets = new List<SearchFacetGroup>();

        if (typeCountMap.Count > 0)
        {
            var typeIds = typeCountMap.Keys.ToList();
            var typeNames = await db.ProductTypes
                .AsNoTracking()
                .Where(pt => typeIds.Contains(pt.Id))
                .Select(pt => new { pt.Id, pt.Name })
                .ToDictionaryAsync(pt => pt.Id, pt => pt.Name ?? "Other", ct);

            var typeBuckets = typeCountMap
                .Where(kvp => typeNames.ContainsKey(kvp.Key))
                .Select(kvp => new SearchFacetValue
                {
                    Key = kvp.Key.ToString(),
                    Label = typeNames[kvp.Key],
                    Count = kvp.Value
                })
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Label)
                .ToList();

            if (typeBuckets.Count > 0)
            {
                facets.Add(new SearchFacetGroup { Key = "productType", Label = "Product Type", Values = typeBuckets });
            }
        }

        if (collCountMap.Count > 0)
        {
            var collBuckets = collCountMap
                .Select(kvp => new SearchFacetValue { Key = kvp.Key.Id.ToString(), Label = kvp.Key.Name, Count = kvp.Value })
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Label)
                .ToList();

            facets.Add(new SearchFacetGroup { Key = "collection", Label = "Collection", Values = collBuckets });
        }

        foreach (var fg in filterRootSets
            .GroupBy(kvp => (kvp.Key.GroupId, kvp.Key.GroupName))
            .OrderBy(g => g.Key.GroupName))
        {
            var values = fg
                .Select(kvp => new SearchFacetValue { Key = kvp.Key.Id.ToString(), Label = kvp.Key.Name, Count = kvp.Value.Count })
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

    private static double ComputeMatchScore(
        ProductRoot root,
        ProductRootTranslation? translation,
        List<SearchTextAnalyzer.AnalyzedQueryToken> tokens,
        bool allowFuzzy) =>
        ComputeMatchScore(
            root.RootName,
            root.Description,
            root.Vendor,
            translation?.RootName,
            translation?.Description,
            root.Products.Select(p => p.Sku),
            root.Products.Select(p => p.Name),
            root.Collections.Select(c => c.Name ?? string.Empty),
            root.ProductRootTags.Select(prt => prt.ProductTag?.Name ?? string.Empty),
            root.ProductType?.Name,
            tokens,
            allowFuzzy);

    private static double ComputeMatchScore(
        string? rootName,
        string? rootDescription,
        string? vendor,
        string? translatedName,
        string? translatedDescription,
        IEnumerable<string?> variantSkus,
        IEnumerable<string?> variantNamesEnumerable,
        IEnumerable<string> collectionNamesEnumerable,
        IEnumerable<string> tagNamesEnumerable,
        string? productTypeName,
        List<SearchTextAnalyzer.AnalyzedQueryToken> tokens,
        bool allowFuzzy)
    {
        var name = !string.IsNullOrWhiteSpace(translatedName)
            ? $"{translatedName} {rootName ?? string.Empty}"
            : (rootName ?? string.Empty);
        var description = !string.IsNullOrWhiteSpace(translatedDescription)
            ? $"{translatedDescription} {rootDescription ?? string.Empty}"
            : (rootDescription ?? string.Empty);
        var skus = string.Join(' ', variantSkus.Select(s => s ?? string.Empty));
        var variantNames = string.Join(' ', variantNamesEnumerable.Select(n => n ?? string.Empty));
        var collections = string.Join(' ', collectionNamesEnumerable);
        var tags = string.Join(' ', tagNamesEnumerable);
        var vendorText = vendor ?? string.Empty;
        var typeName = productTypeName ?? string.Empty;

        // Pre-tokenize fields lazily only when stem/fuzzy comparison is needed
        List<(string Token, string Stem, double FieldWeight, bool IsFuzzyEligible)>? analyzedDocTokens = null;

        double total = 0;
        foreach (var qToken in tokens)
        {
            double tokenScore = 0;

            // Direct exact/substring matches
            if (name.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += name.StartsWith(qToken.Raw, StringComparison.OrdinalIgnoreCase) ? 10.0 : 6.0;
            }
            if (skus.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 8.0;
            }
            if (variantNames.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 4.0;
            }
            if (vendorText.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase) ||
                tags.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase) ||
                typeName.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase) ||
                collections.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 3.0;
            }
            if (description.Contains(qToken.Raw, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 1.5;
            }

            // Stemmed or fuzzy typo match fallback per token
            if (tokenScore <= 0)
            {
                analyzedDocTokens ??= BuildWeightedDocTokens(
                    name, skus, variantNames, vendorText, tags, typeName, collections, description);

                double bestFallbackScore = 0;
                foreach (var (docTok, docStem, fieldWeight, isFuzzyEligible) in analyzedDocTokens)
                {
                    if (string.Equals(docStem, qToken.Stem, StringComparison.Ordinal))
                    {
                        var candidate = fieldWeight * 0.85;
                        if (candidate > bestFallbackScore)
                        {
                            bestFallbackScore = candidate;
                        }
                        continue;
                    }

                    if (allowFuzzy && qToken.MaxFuzzyDistance > 0 && isFuzzyEligible)
                    {
                        var bestDist = int.MaxValue;
                        if (SearchTextAnalyzer.TryFuzzyMatch(qToken.Raw, docTok, out var distRaw))
                        {
                            bestDist = distRaw;
                        }

                        if (SearchTextAnalyzer.TryFuzzyMatch(qToken.Stem, docStem, out var distStem) &&
                            distStem < bestDist)
                        {
                            bestDist = distStem;
                        }

                        if (bestDist <= 2)
                        {
                            var factor = bestDist == 1 ? 0.55 : 0.35;
                            var candidate = fieldWeight * factor;
                            if (candidate > bestFallbackScore)
                            {
                                bestFallbackScore = candidate;
                            }
                        }
                    }
                }

                tokenScore = bestFallbackScore;
            }

            if (tokenScore <= 0)
            {
                return 0;
            }

            total += tokenScore;
        }

        return total;
    }

    private static List<(string Token, string Stem, double FieldWeight, bool IsFuzzyEligible)> BuildWeightedDocTokens(
        string name,
        string skus,
        string variantNames,
        string vendor,
        string tags,
        string typeName,
        string collections,
        string description)
    {
        var list = new List<(string, string, double, bool)>();
        AppendField(list, name, 6.0, isFuzzyEligible: true);
        AppendField(list, skus, 8.0, isFuzzyEligible: false);
        AppendField(list, variantNames, 4.0, isFuzzyEligible: true);
        AppendField(list, vendor, 3.0, isFuzzyEligible: true);
        AppendField(list, tags, 3.0, isFuzzyEligible: true);
        AppendField(list, typeName, 3.0, isFuzzyEligible: true);
        AppendField(list, collections, 3.0, isFuzzyEligible: true);
        AppendField(list, description, 1.5, isFuzzyEligible: true);
        return list;

        static void AppendField(List<(string, string, double, bool)> target, string text, double weight, bool isFuzzyEligible)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            foreach (var tok in SearchTextAnalyzer.Tokenize(text))
            {
                target.Add((tok, SearchTextAnalyzer.Stem(tok), weight, isFuzzyEligible));
            }
        }
    }

    private sealed class CandidateRootStub
    {
        public Guid Id { get; init; }
        public string? RootName { get; init; }
        public string? Description { get; init; }
        public string? Vendor { get; init; }
        public string? TypeName { get; init; }
    }

    private sealed record ScoredCandidate(
        Guid RootId,
        string DisplayName,
        double Score,
        decimal MinPrice,
        DateTime DateCreated);
}
