using System.Diagnostics;
using Merchello.Core.Data;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Built-in zero-infrastructure SQLite / SQL Server search provider (<c>database</c>) (P5.4).
/// Respects <see cref="ProductRoot.Status"/>, scheduling windows, and <see cref="ProductRoot.NoIndex"/>.
/// Aggregates prices and facets in memory to stay 100% compatible with Umbraco's SQLite provider (zero ef_min/ef_max).
/// </summary>
public class DatabaseSearchProvider(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloMultiStoreService? multiStoreService = null) : SearchProviderBase
{
    public const string ProviderKey = "database";
    private const int MaxScoredCandidates = 2_000;
    private const int MaxSqlTokens = 16;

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

            var warehouseTask = multiStoreService.GetAllowedWarehouseIdsAsync(query.StoreId.Value, ct);
            allowedWarehouseIds = warehouseTask != null ? await warehouseTask : null;
        }

        var normalizedCulture = string.IsNullOrWhiteSpace(query.Culture) ? null : query.Culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];
        var term = query.Query?.Trim();
        var tokens = string.IsNullOrWhiteSpace(term)
            ? []
            : term.Split([' ', '-', '_', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var normalizedSort = (query.SortBy ?? "relevance").Trim().ToLowerInvariant();
        var isPriceSort = normalizedSort is "price-asc" or "price_asc" or "price-desc" or "price_desc";
        var isNameSort = normalizedSort is "name-asc" or "name_asc" or "name-desc" or "name_desc";

        int totalCount;
        List<Guid> pageRootIds;
        List<ProductRoot> pageRoots;
        Dictionary<Guid, ProductRootTranslation> translationsByRoot;
        Dictionary<Guid, double> scoresByRoot;
        List<SearchFacetGroup> facets;
        Dictionary<Guid, HashSet<Guid>> explodedBundleInStockWarehouses;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (totalCount, pageRootIds, pageRoots, translationsByRoot, scoresByRoot, facets, explodedBundleInStockWarehouses) =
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

                    var q = BuildFilteredRootsQuery(
                        db, query, allowedProductIds, allowedWarehouseIds, inStockExplodedBundleIds, tokens, normalizedCulture, neutralCulture, nowUtc);

                    var matchedTotal = await q.CountAsync(ct);
                    if (matchedTotal == 0)
                    {
                        return (0, new List<Guid>(), new List<ProductRoot>(),
                            new Dictionary<Guid, ProductRootTranslation>(), new Dictionary<Guid, double>(),
                            new List<SearchFacetGroup>(), bundleInStockWarehouses);
                    }

                    var computedFacets = query.IncludeFacets
                        ? await BuildFacetsFromQueryAsync(db, q, ct)
                        : [];

                    var winningScores = new Dictionary<Guid, double>();
                    List<Guid> winningIds;

                    // Path 1: Pure SQL paging when sorting by non-localized name or blank-query default relevance.
                    var canPageInSql = normalizedCulture == null &&
                        (isNameSort || (tokens.Length == 0 && !isPriceSort));
                    if (canPageInSql)
                    {
                        var orderedSql = normalizedSort is "name-desc" or "name_desc"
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
                    else if (isPriceSort)
                    {
                        // Path 2: Lightweight scalar price projection (SQLite-safe: no Min/Max in EF Select).
                        var variantPriceRows = await q
                            .SelectMany(pr => pr.Products, (pr, p) => new
                            {
                                RootId = pr.Id,
                                pr.RootName,
                                VariantName = p.Name,
                                p.Default,
                                p.Price
                            })
                            .ToListAsync(ct);

                        var localizedNames = await LoadLocalizedNamesAsync(
                            db, q.Select(pr => pr.Id), normalizedCulture, neutralCulture, ct);

                        var priceByRoot = new Dictionary<Guid, (decimal MinPrice, string DisplayName)>();
                        foreach (var grp in variantPriceRows.GroupBy(r => r.RootId))
                        {
                            var minPrice = decimal.MaxValue;
                            string? rootName = null;
                            string? defaultVariantName = null;
                            string? firstVariantName = null;
                            foreach (var row in grp)
                            {
                                if (row.Price < minPrice) minPrice = row.Price;
                                rootName ??= row.RootName;
                                firstVariantName ??= row.VariantName;
                                if (row.Default) defaultVariantName = row.VariantName;
                            }

                            var displayName = localizedNames.TryGetValue(grp.Key, out var trName) && !string.IsNullOrWhiteSpace(trName)
                                ? trName
                                : (rootName ?? defaultVariantName ?? firstVariantName ?? string.Empty);
                            priceByRoot[grp.Key] = (minPrice, displayName);
                        }

                        var orderedPriced = normalizedSort is "price-desc" or "price_desc"
                            ? priceByRoot
                                .OrderByDescending(kvp => kvp.Value.MinPrice)
                                .ThenBy(kvp => kvp.Value.DisplayName, StringComparer.OrdinalIgnoreCase)
                                .ThenBy(kvp => kvp.Key)
                                .Select(kvp => kvp.Key)
                                .ToList()
                            : priceByRoot
                                .OrderBy(kvp => kvp.Value.MinPrice)
                                .ThenBy(kvp => kvp.Value.DisplayName, StringComparer.OrdinalIgnoreCase)
                                .ThenBy(kvp => kvp.Key)
                                .Select(kvp => kvp.Key)
                                .ToList();

                        var skip = (page - 1) * pageSize;
                        winningIds = skip >= orderedPriced.Count
                            ? []
                            : orderedPriced.GetRange(skip, Math.Min(pageSize, orderedPriced.Count - skip));
                    }
                    else
                    {
                        // Path 3: Bounded lightweight scoring / localized-name projection over SQL-filtered matches.
                        var boundedQuery = matchedTotal > MaxScoredCandidates
                            ? q.OrderBy(pr => (pr.RootName ?? string.Empty).ToLower()).ThenBy(pr => pr.Id).Take(MaxScoredCandidates)
                            : q;

                        var rootStubs = tokens.Length > 0
                            ? await boundedQuery
                                .Select(pr => new CandidateRootStub
                                {
                                    Id = pr.Id,
                                    RootName = pr.RootName,
                                    Description = pr.Description,
                                    TypeName = pr.ProductType != null ? pr.ProductType.Name : null
                                })
                                .ToListAsync(ct)
                            : await boundedQuery
                                .Select(pr => new CandidateRootStub
                                {
                                    Id = pr.Id,
                                    RootName = pr.RootName
                                })
                                .ToListAsync(ct);

                        var candidateIds = rootStubs.Select(r => r.Id).ToList();
                        var variantsByRoot = new Dictionary<Guid, List<(string? Sku, string? Name, bool IsDefault)>>();
                        var collectionsByRoot = new Dictionary<Guid, List<string>>();
                        var trByRoot = new Dictionary<Guid, (string? RootName, string? Description)>();

                        if (candidateIds.Count > 0)
                        {
                            var varStubs = await db.Products
                                .AsNoTracking()
                                .Where(p => candidateIds.Contains(p.ProductRootId))
                                .Select(p => new { p.ProductRootId, p.Sku, p.Name, p.Default })
                                .ToListAsync(ct);

                            foreach (var v in varStubs)
                            {
                                if (!variantsByRoot.TryGetValue(v.ProductRootId, out var list))
                                {
                                    list = [];
                                    variantsByRoot[v.ProductRootId] = list;
                                }
                                list.Add((v.Sku, v.Name, v.Default));
                            }

                            if (tokens.Length > 0)
                            {
                                var collStubs = await db.RootProducts
                                    .AsNoTracking()
                                    .Where(pr => candidateIds.Contains(pr.Id))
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
                            }

                            if (!string.IsNullOrWhiteSpace(normalizedCulture))
                            {
                                var neutral = neutralCulture!;
                                var neutralPrefix = neutral + "-";
                                var trStubs = await db.ProductRootTranslations
                                    .AsNoTracking()
                                    .Where(t => candidateIds.Contains(t.ProductRootId) &&
                                                (t.Culture == normalizedCulture ||
                                                 t.Culture == neutral ||
                                                 t.Culture.StartsWith(neutralPrefix)))
                                    .Select(t => new { t.ProductRootId, t.Culture, t.RootName, t.Description })
                                    .ToListAsync(ct);

                                foreach (var group in trStubs.GroupBy(t => t.ProductRootId))
                                {
                                    var chosen = group.FirstOrDefault(t =>
                                            string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                                        ?? group.First();
                                    trByRoot[group.Key] = (chosen.RootName, chosen.Description);
                                }
                            }
                        }

                        var scoredCandidates = new List<(Guid RootId, string DisplayName, double Score)>(rootStubs.Count);
                        foreach (var stub in rootStubs)
                        {
                            if (!variantsByRoot.TryGetValue(stub.Id, out var variants) || variants.Count == 0)
                            {
                                continue;
                            }

                            trByRoot.TryGetValue(stub.Id, out var tr);
                            double score = 1.0;
                            if (tokens.Length > 0)
                            {
                                collectionsByRoot.TryGetValue(stub.Id, out var collNames);
                                score = ComputeMatchScore(
                                    stub.RootName,
                                    stub.Description,
                                    tr.RootName,
                                    tr.Description,
                                    variants.Select(v => v.Sku),
                                    variants.Select(v => v.Name),
                                    collNames ?? [],
                                    stub.TypeName,
                                    tokens);
                                if (score <= 0)
                                {
                                    continue;
                                }
                            }

                            var defaultVariantName = variants.FirstOrDefault(v => v.IsDefault).Name ?? variants[0].Name;
                            var displayName = !string.IsNullOrWhiteSpace(tr.RootName)
                                ? tr.RootName
                                : (stub.RootName ?? defaultVariantName ?? string.Empty);

                            scoredCandidates.Add((stub.Id, displayName, score));
                        }

                        if (matchedTotal <= MaxScoredCandidates)
                        {
                            matchedTotal = scoredCandidates.Count;
                        }

                        var orderedScored = normalizedSort switch
                        {
                            "name-asc" or "name_asc" => scoredCandidates
                                .OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                                .ThenBy(x => x.RootId)
                                .ToList(),
                            "name-desc" or "name_desc" => scoredCandidates
                                .OrderByDescending(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                                .ThenBy(x => x.RootId)
                                .ToList(),
                            _ => scoredCandidates
                                .OrderByDescending(x => x.Score)
                                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                                .ThenBy(x => x.RootId)
                                .ToList()
                        };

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

                    return (matchedTotal, winningIds, hydratedRoots, trMap, winningScores, computedFacets, bundleInStockWarehouses);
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
            var minPrice = root.Products.Min(p => p.Price);
            var maxPrice = root.Products.Max(p => p.Price);
            var inStock = SearchBundleAvailabilityHelper.IsRootInStock(
                root,
                allowedWarehouseIds,
                explodedBundleInStockWarehouses);

            if (!scoresByRoot.TryGetValue(root.Id, out var score))
            {
                score = tokens.Length == 0 ? 1.0 : ComputeMatchScore(root, translation, tokens);
            }

            var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
            var imageUrl = defaultVariant.Images.FirstOrDefault() ?? root.RootImages.FirstOrDefault();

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
                Score = score,
                ProductTypeName = root.ProductType?.Name,
                CollectionNames = root.Collections.Select(c => c.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).ToList()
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
                             (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc));

            if (allowedProductIds != null)
            {
                var allowedList = allowedProductIds.ToList();
                baseQuery = baseQuery.Where(pr => allowedList.Contains(pr.Id));
            }

            var rootMatches = await baseQuery
                .Where(pr => pr.RootName != null && pr.RootName.ToLower().Contains(normalized))
                .Select(pr => pr.RootName!)
                .Distinct()
                .Take(limit * 3)
                .ToListAsync(ct);

            if (!string.IsNullOrWhiteSpace(normalizedCulture))
            {
                var neutral = neutralCulture!;
                var neutralPrefix = neutral + "-";
                var trMatches = await db.ProductRootTranslations
                    .AsNoTracking()
                    .Where(t =>
                        t.RootName != null &&
                        t.RootName.ToLower().Contains(normalized) &&
                        (t.Culture == normalizedCulture ||
                         t.Culture == neutral ||
                         t.Culture.StartsWith(neutralPrefix)))
                    .Join(baseQuery, t => t.ProductRootId, pr => pr.Id, (t, _) => t.RootName!)
                    .Distinct()
                    .Take(limit * 3)
                    .ToListAsync(ct);
                rootMatches.AddRange(trMatches);
            }

            return rootMatches;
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

    private static IQueryable<ProductRoot> BuildFilteredRootsQuery(
        MerchelloDbContext db,
        SearchQuery query,
        HashSet<Guid>? allowedProductIds,
        HashSet<Guid>? allowedWarehouseIds,
        HashSet<Guid> inStockExplodedBundleIds,
        string[] tokens,
        string? normalizedCulture,
        string? neutralCulture,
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
            var allowedList = allowedProductIds.ToList();
            q = q.Where(pr => allowedList.Contains(pr.Id));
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
                            : (!p.ProductWarehouses.Any(pw => pw.TrackStock) ||
                               p.ProductWarehouses.Any(pw => pw.TrackStock && pw.Stock > pw.ReservedStock) ||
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
            if (db.Database.IsSqlite())
            {
                var minPriceDouble = (double)query.MinPrice.Value;
                q = q.Where(pr => pr.Products.Any(p => (double)p.Price >= minPriceDouble));
            }
            else
            {
                var minPrice = query.MinPrice.Value;
                q = q.Where(pr => pr.Products.Any(p => p.Price >= minPrice));
            }
        }

        if (query.MaxPrice.HasValue)
        {
            if (db.Database.IsSqlite())
            {
                var maxPriceDouble = (double)query.MaxPrice.Value;
                q = q.Where(pr => pr.Products.Any(p => (double)p.Price <= maxPriceDouble));
            }
            else
            {
                var maxPrice = query.MaxPrice.Value;
                q = q.Where(pr => pr.Products.Any(p => p.Price <= maxPrice));
            }
        }

        if (tokens.Length > 0)
        {
            foreach (var rawToken in tokens.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxSqlTokens))
            {
                var tokenLower = rawToken.ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(normalizedCulture))
                {
                    var neutral = neutralCulture!;
                    var neutralPrefix = neutral + "-";
                    q = q.Where(pr =>
                        (pr.RootName != null && pr.RootName.ToLower().Contains(tokenLower)) ||
                        (pr.Description != null && pr.Description.ToLower().Contains(tokenLower)) ||
                        (pr.ProductType != null && pr.ProductType.Name != null && pr.ProductType.Name.ToLower().Contains(tokenLower)) ||
                        pr.Collections.Any(c => c.Name != null && c.Name.ToLower().Contains(tokenLower)) ||
                        pr.Products.Any(p =>
                            (p.Sku != null && p.Sku.ToLower().Contains(tokenLower)) ||
                            (p.Name != null && p.Name.ToLower().Contains(tokenLower))) ||
                        db.ProductRootTranslations.Any(t =>
                            t.ProductRootId == pr.Id &&
                            (t.Culture == normalizedCulture ||
                             t.Culture == neutral ||
                             t.Culture.StartsWith(neutralPrefix)) &&
                            ((t.RootName != null && t.RootName.ToLower().Contains(tokenLower)) ||
                             (t.Description != null && t.Description.ToLower().Contains(tokenLower)))));
                }
                else
                {
                    q = q.Where(pr =>
                        (pr.RootName != null && pr.RootName.ToLower().Contains(tokenLower)) ||
                        (pr.Description != null && pr.Description.ToLower().Contains(tokenLower)) ||
                        (pr.ProductType != null && pr.ProductType.Name != null && pr.ProductType.Name.ToLower().Contains(tokenLower)) ||
                        pr.Collections.Any(c => c.Name != null && c.Name.ToLower().Contains(tokenLower)) ||
                        pr.Products.Any(p =>
                            (p.Sku != null && p.Sku.ToLower().Contains(tokenLower)) ||
                            (p.Name != null && p.Name.ToLower().Contains(tokenLower))));
                }
            }
        }

        return q;
    }

    private static async Task<Dictionary<Guid, string>> LoadLocalizedNamesAsync(
        MerchelloDbContext db,
        IQueryable<Guid> matchingRootIds,
        string? normalizedCulture,
        string? neutralCulture,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, string>();
        if (string.IsNullOrWhiteSpace(normalizedCulture))
        {
            return result;
        }

        var neutral = neutralCulture!;
        var neutralPrefix = neutral + "-";
        var rows = await db.ProductRootTranslations
            .AsNoTracking()
            .Where(t => matchingRootIds.Contains(t.ProductRootId) &&
                        t.RootName != null &&
                        (t.Culture == normalizedCulture ||
                         t.Culture == neutral ||
                         t.Culture.StartsWith(neutralPrefix)))
            .Select(t => new { t.ProductRootId, t.Culture, t.RootName })
            .ToListAsync(ct);

        foreach (var group in rows.GroupBy(t => t.ProductRootId))
        {
            var chosen = group.FirstOrDefault(t =>
                    string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                ?? group.First();
            if (!string.IsNullOrWhiteSpace(chosen.RootName))
            {
                result[group.Key] = chosen.RootName;
            }
        }

        return result;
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

    private static double ComputeMatchScore(ProductRoot root, ProductRootTranslation? translation, string[] tokens) =>
        ComputeMatchScore(
            root.RootName,
            root.Description,
            translation?.RootName,
            translation?.Description,
            root.Products.Select(p => p.Sku),
            root.Products.Select(p => p.Name),
            root.Collections.Select(c => c.Name ?? string.Empty),
            root.ProductType?.Name,
            tokens);

    private static double ComputeMatchScore(
        string? rootName,
        string? rootDescription,
        string? translatedName,
        string? translatedDescription,
        IEnumerable<string?> variantSkus,
        IEnumerable<string?> variantNamesEnumerable,
        IEnumerable<string> collectionNamesEnumerable,
        string? productTypeName,
        string[] tokens)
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
        var typeName = productTypeName ?? string.Empty;

        double total = 0;
        foreach (var token in tokens)
        {
            double tokenScore = 0;
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += name.StartsWith(token, StringComparison.OrdinalIgnoreCase) ? 10.0 : 6.0;
            }
            if (skus.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 8.0;
            }
            if (variantNames.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 4.0;
            }
            if (typeName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                collections.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 3.0;
            }
            if (description.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 1.5;
            }

            if (tokenScore <= 0)
            {
                return 0;
            }

            total += tokenScore;
        }

        return total;
    }

    private sealed class CandidateRootStub
    {
        public Guid Id { get; init; }
        public string? RootName { get; init; }
        public string? Description { get; init; }
        public string? TypeName { get; init; }
    }
}
