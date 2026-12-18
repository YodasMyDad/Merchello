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

    internal static async Task<Dictionary<Guid, int>> LoadSalesQuantityByRootAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        Guid? storeId,
        CancellationToken ct)
    {
        var salesByRoot = new Dictionary<Guid, int>();

        var variantToRoot = new Dictionary<Guid, Guid>();
        if (targetRootIds != null)
        {
            if (targetRootIds.Count == 0)
            {
                return salesByRoot;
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
                    ? lineQuery.Where(li => li.Order!.StoreId == null || li.Order.StoreId == sid)
                    : lineQuery.Where(li => li.Order!.StoreId == sid);
            }

            var lineRows = await lineQuery
                .Select(li => new { ProductId = li.ProductId!.Value, li.Quantity })
                .ToListAsync(ct);

            foreach (var row in lineRows)
            {
                if (variantToRoot.TryGetValue(row.ProductId, out var rootId))
                {
                    salesByRoot[rootId] = salesByRoot.GetValueOrDefault(rootId) + row.Quantity;
                }
            }
        }

        return salesByRoot;
    }

    internal static async Task<Dictionary<Guid, RatingSummary>> LoadApprovedRatingsByRootAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetRootIds,
        Guid? storeId,
        CancellationToken ct)
    {
        var accumulators = new Dictionary<Guid, (long Sum, int Count)>();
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

                var rows = await query
                    .Select(r => new { r.ProductRootId, r.Rating })
                    .ToListAsync(ct);

                AccumulateRatings(accumulators, rows.Select(r => (r.ProductRootId, r.Rating)));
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

            var rows = await query
                .Select(r => new { r.ProductRootId, r.Rating })
                .ToListAsync(ct);

            AccumulateRatings(accumulators, rows.Select(r => (r.ProductRootId, r.Rating)));
        }

        var result = new Dictionary<Guid, RatingSummary>(accumulators.Count);
        foreach (var (rootId, (sum, count)) in accumulators)
        {
            if (count > 0)
            {
                result[rootId] = new RatingSummary(Math.Round((double)sum / count, 4), count);
            }
        }

        return result;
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

    private static void AccumulateRatings(
        Dictionary<Guid, (long Sum, int Count)> accumulators,
        IEnumerable<(Guid ProductRootId, int Rating)> rows)
    {
        foreach (var (rootId, rating) in rows)
        {
            var clamped = Math.Clamp(rating, 1, 5);
            if (accumulators.TryGetValue(rootId, out var current))
            {
                accumulators[rootId] = (current.Sum + clamped, current.Count + 1);
            }
            else
            {
                accumulators[rootId] = (clamped, 1);
            }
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
