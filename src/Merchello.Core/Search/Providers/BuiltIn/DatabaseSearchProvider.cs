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
        if (multiStoreService != null && query.StoreId.HasValue && query.StoreId.Value != Guid.Empty)
        {
            allowedProductIds = await multiStoreService.GetAllowedProductRootIdsAsync(query.StoreId.Value, ct);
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
        }

        var normalizedCulture = string.IsNullOrWhiteSpace(query.Culture) ? null : query.Culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];

        List<ProductRoot> roots;
        Dictionary<Guid, ProductRootTranslation> translationsByRoot = [];
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (roots, translationsByRoot) = await scope.ExecuteWithContextAsync(async db =>
            {
                IQueryable<ProductRoot> q = db.RootProducts
                    .AsNoTracking()
                    .Where(pr => !pr.NoIndex &&
                                 pr.Status == ProductStatus.Active &&
                                 (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                 (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc));

                if (allowedProductIds != null)
                {
                    var allowedList = allowedProductIds.ToList();
                    q = q.Where(pr => allowedList.Contains(pr.Id));
                }

                var foundRoots = await q
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.Filters)
                            .ThenInclude(f => f.ParentGroup)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .ToListAsync(ct);

                var trMap = new Dictionary<Guid, ProductRootTranslation>();
                if (!string.IsNullOrWhiteSpace(normalizedCulture) && foundRoots.Count > 0)
                {
                    var rootIds = foundRoots.Select(r => r.Id).ToList();
                    var trRows = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => rootIds.Contains(t.ProductRootId) &&
                                    (t.Culture == normalizedCulture ||
                                     (neutralCulture != null &&
                                      (t.Culture == neutralCulture || t.Culture.StartsWith(neutralCulture + "-")))))
                        .ToListAsync(ct);

                    foreach (var group in trRows.GroupBy(t => t.ProductRootId))
                    {
                        trMap[group.Key] = group.FirstOrDefault(t =>
                                string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                            ?? group.First();
                    }
                }

                return (foundRoots, trMap);
            });
            scope.Complete();
        }

        var term = query.Query?.Trim();
        var tokens = string.IsNullOrWhiteSpace(term)
            ? []
            : term.Split([' ', '-', '_', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var scored = new List<(ProductRoot Root, SearchHit Hit, List<ProductFilter> Filters)>();

        foreach (var root in roots)
        {
            if (root.Products.Count == 0)
            {
                continue;
            }

            if (query.ProductTypeIds is { Count: > 0 } typeIds && !typeIds.Contains(root.ProductTypeId))
            {
                continue;
            }

            if (query.CollectionIds is { Count: > 0 } collIds && !root.Collections.Any(c => collIds.Contains(c.Id)))
            {
                continue;
            }

            var rootFilters = root.Products.SelectMany(p => p.Filters).DistinctBy(f => f.Id).ToList();
            if (query.FilterIds is { Count: > 0 } filterIds && !rootFilters.Any(f => filterIds.Contains(f.Id)))
            {
                continue;
            }

            var minPrice = root.Products.Min(p => p.Price);
            var maxPrice = root.Products.Max(p => p.Price);
            if (query.MinPrice.HasValue && maxPrice < query.MinPrice.Value)
            {
                continue;
            }

            if (query.MaxPrice.HasValue && minPrice > query.MaxPrice.Value)
            {
                continue;
            }

            var inStock = root.IsDigitalProduct || root.Products.Any(p =>
                p.AvailableForPurchase && p.CanPurchase &&
                (!p.ProductWarehouses.Any(pw => pw.TrackStock) ||
                 p.ProductWarehouses.Where(pw => pw.TrackStock).Sum(pw => Math.Max(0, pw.Stock - pw.ReservedStock)) > 0));
            if (query.InStockOnly == true && !inStock)
            {
                continue;
            }

            translationsByRoot.TryGetValue(root.Id, out var translation);

            double score = 1.0;
            if (tokens.Length > 0)
            {
                score = ComputeMatchScore(root, translation, tokens);
                if (score <= 0)
                {
                    continue;
                }
            }

            var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
            var imageUrl = defaultVariant.Images.FirstOrDefault() ?? root.RootImages.FirstOrDefault();

            scored.Add((root, new SearchHit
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
            }, rootFilters));
        }

        var facets = query.IncludeFacets ? BuildFacets(scored) : [];

        var ordered = (query.SortBy ?? "relevance").ToLowerInvariant() switch
        {
            "price-asc" => scored.OrderBy(x => x.Hit.MinPrice).ThenBy(x => x.Hit.Name),
            "price-desc" => scored.OrderByDescending(x => x.Hit.MinPrice).ThenBy(x => x.Hit.Name),
            "name-asc" => scored.OrderBy(x => x.Hit.Name),
            "name-desc" => scored.OrderByDescending(x => x.Hit.Name),
            _ => scored.OrderByDescending(x => x.Hit.Score).ThenBy(x => x.Hit.Name)
        };

        var totalCount = scored.Count;
        var pageHits = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => x.Hit)
            .ToList();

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
                var publishedRootIds = await baseQuery.Select(pr => pr.Id).ToListAsync(ct);
                if (publishedRootIds.Count > 0)
                {
                    var trMatches = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => publishedRootIds.Contains(t.ProductRootId) &&
                                    (t.Culture == normalizedCulture ||
                                     (neutralCulture != null &&
                                      (t.Culture == neutralCulture || t.Culture.StartsWith(neutralCulture + "-")))) &&
                                    t.RootName != null &&
                                    t.RootName.ToLower().Contains(normalized))
                        .Select(t => t.RootName!)
                        .Distinct()
                        .Take(limit * 3)
                        .ToListAsync(ct);
                    rootMatches.AddRange(trMatches);
                }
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

    private static double ComputeMatchScore(ProductRoot root, ProductRootTranslation? translation, string[] tokens)
    {
        var name = !string.IsNullOrWhiteSpace(translation?.RootName)
            ? $"{translation.RootName} {root.RootName ?? string.Empty}"
            : (root.RootName ?? string.Empty);
        var description = !string.IsNullOrWhiteSpace(translation?.Description)
            ? $"{translation.Description} {root.Description ?? string.Empty}"
            : (root.Description ?? string.Empty);
        var skus = string.Join(' ', root.Products.Select(p => p.Sku ?? string.Empty));
        var variantNames = string.Join(' ', root.Products.Select(p => p.Name ?? string.Empty));
        var collections = string.Join(' ', root.Collections.Select(c => c.Name ?? string.Empty));
        var typeName = root.ProductType?.Name ?? string.Empty;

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

    private static List<SearchFacetGroup> BuildFacets(
        List<(ProductRoot Root, SearchHit Hit, List<ProductFilter> Filters)> matched)
    {
        var facets = new List<SearchFacetGroup>();

        var typeBuckets = matched
            .Where(x => x.Root.ProductType != null)
            .GroupBy(x => (x.Root.ProductTypeId, Name: x.Root.ProductType!.Name ?? "Other"))
            .Select(g => new SearchFacetValue
            {
                Key = g.Key.ProductTypeId.ToString(),
                Label = g.Key.Name,
                Count = g.Count()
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

        var collectionBuckets = matched
            .SelectMany(x => x.Root.Collections.Select(c => (c.Id, Name: c.Name ?? string.Empty)))
            .Where(c => !string.IsNullOrEmpty(c.Name))
            .GroupBy(c => (c.Id, c.Name))
            .Select(g => new SearchFacetValue
            {
                Key = g.Key.Id.ToString(),
                Label = g.Key.Name,
                Count = g.Count()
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

        var filterGroups = matched
            .SelectMany(x => x.Filters.Where(f => f.ParentGroup != null))
            .GroupBy(f => (GroupId: f.ProductFilterGroupId, GroupName: f.ParentGroup!.Name ?? "Filter"))
            .OrderBy(g => g.Key.GroupName);

        foreach (var fg in filterGroups)
        {
            var values = fg
                .GroupBy(f => (f.Id, Name: f.Name ?? string.Empty))
                .Select(g => new SearchFacetValue
                {
                    Key = g.Key.Id.ToString(),
                    Label = g.Key.Name,
                    Count = g.Count()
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
}
