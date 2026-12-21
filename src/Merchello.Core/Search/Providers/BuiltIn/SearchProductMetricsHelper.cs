using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Reviews.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Shared SQLite-safe merchandising metrics loader for search providers (<c>bestselling</c>, <c>rating</c>,
/// <c>featured</c>, and <c>newest</c> sorts). Chunks all <c>IN</c> clauses at 500 IDs and performs
/// aggregation in memory without SQLite-incompatible <c>Min()</c>/<c>Max()</c> EF projections.
/// </summary>
internal static class SearchProductMetricsHelper
{
    private const int SqlChunkSize = 500;

    internal readonly record struct RatingSummary(double AverageRating, int ReviewCount);

    internal readonly record struct StoreMetricsBreakdown<T>(
        T GlobalValue,
        T LegacyNullStoreValue,
        Dictionary<Guid, T> ByStore);

    internal readonly record struct RatingAccumulator(long Sum, int Count)
    {
        public RatingSummary ToSummary() =>
            Count > 0 ? new RatingSummary(Math.Round((double)Sum / Count, 4), Count) : default;
    }

    internal static async Task<Dictionary<Guid, int>> LoadSalesQuantityByRootAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        Guid? storeId,
        CancellationToken ct)
    {
        var salesByRoot = new Dictionary<Guid, int>();

        var variantToRoot = await LoadVariantToRootMapAsync(db, targetRootIds, ct);
        if (variantToRoot.Count == 0)
        {
            return salesByRoot;
        }

        var variantIds = variantToRoot.Keys.ToList();
        var effectiveStoreId = storeId.HasValue && storeId.Value != Guid.Empty ? storeId.Value : (Guid?)null;
        var includeNullStore = !effectiveStoreId.HasValue ||
            await db.MerchelloStores.AsNoTracking().AnyAsync(s => s.Id == effectiveStoreId.Value && s.IsDefault, ct);

        foreach (var chunk in variantIds.Chunk(SqlChunkSize))
        {
            var chunkIds = chunk.ToList();
            var lineQuery = db.LineItems
                .AsNoTracking()
                .Where(li => li.LineItemType == LineItemType.Product &&
                             li.ProductId != null &&
                             chunkIds.Contains(li.ProductId.Value) &&
                             li.Order != null &&
                             li.Order.Status == OrderStatus.Completed &&
                             li.Order.Invoice != null &&
                             !li.Order.Invoice.IsDeleted &&
                             !li.Order.Invoice.IsCancelled);

            if (effectiveStoreId.HasValue)
            {
                var sid = effectiveStoreId.Value;
                lineQuery = includeNullStore
                    ? lineQuery.Where(li => (li.Order!.StoreId ?? li.Order.Invoice!.StoreId) == null ||
                                            (li.Order!.StoreId ?? li.Order.Invoice!.StoreId) == sid)
                    : lineQuery.Where(li => (li.Order!.StoreId ?? li.Order.Invoice!.StoreId) == sid);
            }

            var grouped = await lineQuery
                .GroupBy(li => li.ProductId!.Value)
                .Select(g => new { ProductId = g.Key, Quantity = g.Sum(x => x.Quantity) })
                .ToListAsync(ct);

            foreach (var row in grouped)
            {
                if (variantToRoot.TryGetValue(row.ProductId, out var rootId))
                {
                    salesByRoot[rootId] = salesByRoot.GetValueOrDefault(rootId) + row.Quantity;
                }
            }
        }

        return salesByRoot;
    }

    internal static async Task<Dictionary<Guid, StoreMetricsBreakdown<int>>> LoadSalesQuantityByRootAndStoreAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        CancellationToken ct)
    {
        var variantToRoot = await LoadVariantToRootMapAsync(db, targetRootIds, ct);
        if (variantToRoot.Count == 0)
        {
            return [];
        }

        var variantIds = variantToRoot.Keys.ToList();
        var globalTotals = new Dictionary<Guid, int>();
        var nullTotals = new Dictionary<Guid, int>();
        var perStoreTotals = new Dictionary<Guid, Dictionary<Guid, int>>();

        foreach (var chunk in variantIds.Chunk(SqlChunkSize))
        {
            var chunkIds = chunk.ToList();
            var grouped = await db.LineItems
                .AsNoTracking()
                .Where(li => li.LineItemType == LineItemType.Product &&
                             li.ProductId != null &&
                             chunkIds.Contains(li.ProductId.Value) &&
                             li.Order != null &&
                             li.Order.Status == OrderStatus.Completed &&
                             li.Order.Invoice != null &&
                             !li.Order.Invoice.IsDeleted &&
                             !li.Order.Invoice.IsCancelled)
                .GroupBy(li => new
                {
                    ProductId = li.ProductId!.Value,
                    StoreId = li.Order!.StoreId ?? li.Order.Invoice!.StoreId
                })
                .Select(g => new { g.Key.ProductId, g.Key.StoreId, Quantity = g.Sum(x => x.Quantity) })
                .ToListAsync(ct);

            foreach (var row in grouped)
            {
                if (!variantToRoot.TryGetValue(row.ProductId, out var rootId))
                {
                    continue;
                }

                globalTotals[rootId] = globalTotals.GetValueOrDefault(rootId) + row.Quantity;
                if (row.StoreId.HasValue)
                {
                    if (!perStoreTotals.TryGetValue(rootId, out var storeMap))
                    {
                        storeMap = [];
                        perStoreTotals[rootId] = storeMap;
                    }

                    storeMap[row.StoreId.Value] = storeMap.GetValueOrDefault(row.StoreId.Value) + row.Quantity;
                }
                else
                {
                    nullTotals[rootId] = nullTotals.GetValueOrDefault(rootId) + row.Quantity;
                }
            }
        }

        var result = new Dictionary<Guid, StoreMetricsBreakdown<int>>(globalTotals.Count);
        foreach (var (rootId, globalQty) in globalTotals)
        {
            result[rootId] = new StoreMetricsBreakdown<int>(
                globalQty,
                nullTotals.GetValueOrDefault(rootId),
                perStoreTotals.TryGetValue(rootId, out var map) ? map : []);
        }

        return result;
    }

    internal static async Task<Dictionary<Guid, RatingSummary>> LoadApprovedRatingsByRootAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        Guid? storeId,
        CancellationToken ct)
    {
        var accumulators = new Dictionary<Guid, RatingAccumulator>();
        var effectiveStoreId = storeId.HasValue && storeId.Value != Guid.Empty ? storeId.Value : (Guid?)null;
        var includeNullStore = !effectiveStoreId.HasValue ||
            await db.MerchelloStores.AsNoTracking().AnyAsync(s => s.Id == effectiveStoreId.Value && s.IsDefault, ct);

        if (targetRootIds != null)
        {
            if (targetRootIds.Count == 0)
            {
                return [];
            }

            foreach (var chunk in targetRootIds.Chunk(SqlChunkSize))
            {
                var chunkIds = chunk.ToList();
                var query = db.ProductReviews
                    .AsNoTracking()
                    .Where(r => r.Status == ReviewStatus.Approved &&
                                chunkIds.Contains(r.ProductRootId));

                if (effectiveStoreId.HasValue)
                {
                    var sid = effectiveStoreId.Value;
                    query = includeNullStore
                        ? query.Where(r => r.StoreId == null || r.StoreId == sid)
                        : query.Where(r => r.StoreId == sid);
                }

                var grouped = await query
                    .GroupBy(r => r.ProductRootId)
                    .Select(g => new { ProductRootId = g.Key, Sum = g.Sum(r => (long)r.Rating), Count = g.Count() })
                    .ToListAsync(ct);

                foreach (var row in grouped)
                {
                    AccumulateGroupedRating(accumulators, row.ProductRootId, row.Sum, row.Count);
                }
            }
        }
        else
        {
            var query = db.ProductReviews
                .AsNoTracking()
                .Where(r => r.Status == ReviewStatus.Approved);

            if (effectiveStoreId.HasValue)
            {
                var sid = effectiveStoreId.Value;
                query = includeNullStore
                    ? query.Where(r => r.StoreId == null || r.StoreId == sid)
                    : query.Where(r => r.StoreId == sid);
            }

            var grouped = await query
                .GroupBy(r => r.ProductRootId)
                .Select(g => new { ProductRootId = g.Key, Sum = g.Sum(r => (long)r.Rating), Count = g.Count() })
                .ToListAsync(ct);

            foreach (var row in grouped)
            {
                AccumulateGroupedRating(accumulators, row.ProductRootId, row.Sum, row.Count);
            }
        }

        var result = new Dictionary<Guid, RatingSummary>(accumulators.Count);
        foreach (var (rootId, acc) in accumulators)
        {
            if (acc.Count > 0)
            {
                result[rootId] = acc.ToSummary();
            }
        }

        return result;
    }

    internal static async Task<Dictionary<Guid, StoreMetricsBreakdown<RatingAccumulator>>> LoadApprovedRatingsByRootAndStoreAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        CancellationToken ct)
    {
        var globalAcc = new Dictionary<Guid, RatingAccumulator>();
        var nullAcc = new Dictionary<Guid, RatingAccumulator>();
        var storeAcc = new Dictionary<Guid, Dictionary<Guid, RatingAccumulator>>();

        void MergeRow(Guid rootId, Guid? sid, long sum, int count)
        {
            AccumulateGroupedRating(globalAcc, rootId, sum, count);
            if (sid.HasValue)
            {
                if (!storeAcc.TryGetValue(rootId, out var map))
                {
                    map = [];
                    storeAcc[rootId] = map;
                }

                AccumulateGroupedRating(map, sid.Value, sum, count);
            }
            else
            {
                AccumulateGroupedRating(nullAcc, rootId, sum, count);
            }
        }

        if (targetRootIds != null)
        {
            if (targetRootIds.Count == 0)
            {
                return [];
            }

            foreach (var chunk in targetRootIds.Chunk(SqlChunkSize))
            {
                var chunkIds = chunk.ToList();
                var grouped = await db.ProductReviews
                    .AsNoTracking()
                    .Where(r => r.Status == ReviewStatus.Approved && chunkIds.Contains(r.ProductRootId))
                    .GroupBy(r => new { r.ProductRootId, r.StoreId })
                    .Select(g => new { g.Key.ProductRootId, g.Key.StoreId, Sum = g.Sum(r => (long)r.Rating), Count = g.Count() })
                    .ToListAsync(ct);

                foreach (var row in grouped)
                {
                    MergeRow(row.ProductRootId, row.StoreId, row.Sum, row.Count);
                }
            }
        }
        else
        {
            var grouped = await db.ProductReviews
                .AsNoTracking()
                .Where(r => r.Status == ReviewStatus.Approved)
                .GroupBy(r => new { r.ProductRootId, r.StoreId })
                .Select(g => new { g.Key.ProductRootId, g.Key.StoreId, Sum = g.Sum(r => (long)r.Rating), Count = g.Count() })
                .ToListAsync(ct);

            foreach (var row in grouped)
            {
                MergeRow(row.ProductRootId, row.StoreId, row.Sum, row.Count);
            }
        }

        var result = new Dictionary<Guid, StoreMetricsBreakdown<RatingAccumulator>>(globalAcc.Count);
        foreach (var (rootId, acc) in globalAcc)
        {
            result[rootId] = new StoreMetricsBreakdown<RatingAccumulator>(
                acc,
                nullAcc.GetValueOrDefault(rootId),
                storeAcc.TryGetValue(rootId, out var map) ? map : []);
        }

        return result;
    }

    private static async Task<Dictionary<Guid, Guid>> LoadVariantToRootMapAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        CancellationToken ct)
    {
        var variantToRoot = new Dictionary<Guid, Guid>();
        if (targetRootIds != null)
        {
            if (targetRootIds.Count == 0)
            {
                return variantToRoot;
            }

            foreach (var chunk in targetRootIds.Chunk(SqlChunkSize))
            {
                var chunkIds = chunk.ToList();
                var pairs = await db.Products
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.ProductRootId))
                    .Select(p => new { p.Id, p.ProductRootId })
                    .ToListAsync(ct);

                foreach (var pair in pairs)
                {
                    variantToRoot[pair.Id] = pair.ProductRootId;
                }
            }
        }
        else
        {
            var pairs = await db.Products
                .AsNoTracking()
                .Select(p => new { p.Id, p.ProductRootId })
                .ToListAsync(ct);

            foreach (var pair in pairs)
            {
                variantToRoot[pair.Id] = pair.ProductRootId;
            }
        }

        return variantToRoot;
    }

    internal static async Task<Dictionary<Guid, int>> LoadFeaturedSortOrderByRootAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        Guid? collectionId,
        CancellationToken ct)
    {
        var sortByRoot = new Dictionary<Guid, int>();

        if (targetRootIds != null)
        {
            if (targetRootIds.Count == 0)
            {
                return sortByRoot;
            }

            foreach (var chunk in targetRootIds.Chunk(SqlChunkSize))
            {
                var chunkIds = chunk.ToList();
                var query = db.ProductRootCollections
                    .AsNoTracking()
                    .Where(prc => chunkIds.Contains(prc.ProductRootId));

                if (collectionId.HasValue)
                {
                    var cid = collectionId.Value;
                    query = query.Where(prc => prc.CollectionId == cid);
                }

                var rows = await query
                    .Select(prc => new { prc.ProductRootId, prc.SortOrder })
                    .ToListAsync(ct);

                foreach (var row in rows)
                {
                    if (!sortByRoot.TryGetValue(row.ProductRootId, out var current) || row.SortOrder < current)
                    {
                        sortByRoot[row.ProductRootId] = row.SortOrder;
                    }
                }
            }
        }
        else
        {
            var query = db.ProductRootCollections.AsNoTracking();
            if (collectionId.HasValue)
            {
                var cid = collectionId.Value;
                query = query.Where(prc => prc.CollectionId == cid);
            }

            var rows = await query
                .Select(prc => new { prc.ProductRootId, prc.SortOrder })
                .ToListAsync(ct);

            foreach (var row in rows)
            {
                if (!sortByRoot.TryGetValue(row.ProductRootId, out var current) || row.SortOrder < current)
                {
                    sortByRoot[row.ProductRootId] = row.SortOrder;
                }
            }
        }

        return sortByRoot;
    }

    internal static async Task<Dictionary<Guid, Dictionary<Guid, int>>> LoadAllCollectionSortOrdersByRootAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, Dictionary<Guid, int>>();

        if (targetRootIds != null)
        {
            if (targetRootIds.Count == 0)
            {
                return result;
            }

            foreach (var chunk in targetRootIds.Chunk(SqlChunkSize))
            {
                var chunkIds = chunk.ToList();
                var rows = await db.ProductRootCollections
                    .AsNoTracking()
                    .Where(prc => chunkIds.Contains(prc.ProductRootId))
                    .Select(prc => new { prc.ProductRootId, prc.CollectionId, prc.SortOrder })
                    .ToListAsync(ct);

                AppendCollectionSortRows(result, rows.Select(r => (r.ProductRootId, r.CollectionId, r.SortOrder)));
            }
        }
        else
        {
            var rows = await db.ProductRootCollections
                .AsNoTracking()
                .Select(prc => new { prc.ProductRootId, prc.CollectionId, prc.SortOrder })
                .ToListAsync(ct);

            AppendCollectionSortRows(result, rows.Select(r => (r.ProductRootId, r.CollectionId, r.SortOrder)));
        }

        return result;
    }

    private static void AccumulateGroupedRating<TKey>(
        Dictionary<TKey, RatingAccumulator> accumulators,
        TKey key,
        long sum,
        int count)
        where TKey : notnull
    {
        if (count <= 0)
        {
            return;
        }

        if (accumulators.TryGetValue(key, out var current))
        {
            accumulators[key] = new RatingAccumulator(current.Sum + sum, current.Count + count);
        }
        else
        {
            accumulators[key] = new RatingAccumulator(sum, count);
        }
    }

    private static void AppendCollectionSortRows(
        Dictionary<Guid, Dictionary<Guid, int>> target,
        IEnumerable<(Guid ProductRootId, Guid CollectionId, int SortOrder)> rows)
    {
        foreach (var (rootId, collectionId, sortOrder) in rows)
        {
            if (!target.TryGetValue(rootId, out var map))
            {
                map = [];
                target[rootId] = map;
            }

            map[collectionId] = sortOrder;
        }
    }
}
