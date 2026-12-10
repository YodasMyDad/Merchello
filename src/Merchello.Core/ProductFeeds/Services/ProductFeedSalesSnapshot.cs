using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.ProductFeeds.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Per-run preloaded sales aggregation shared by sales-based feed resolvers (<c>best-sellers</c>, <c>sales-rank</c>).
/// Queries <c>LineItems</c> once per distinct lookback window and aggregates in memory for SQLite &amp; SQL Server parity.
/// </summary>
internal sealed class ProductFeedSalesSnapshot
{
    public required Dictionary<Guid, ProductSalesMetric> ByProductId { get; init; }
    public required int TotalRankedByUnits { get; init; }
    public required int TotalRankedByRevenue { get; init; }

    internal sealed record ProductSalesMetric(
        int UnitsSold,
        decimal RevenueStoreCurrency,
        int UnitsRank,
        int RevenueRank);

    public static string BuildStateKey(int days) => $"sales-snapshot:{days}";

    public static async Task<ProductFeedSalesSnapshot> GetOrLoadAsync(
        ProductFeedRunContext runContext,
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        int days,
        CancellationToken cancellationToken)
    {
        var clampedDays = Math.Clamp(days, 1, 3650);
        var stateKey = BuildStateKey(clampedDays);
        if (runContext.GetState<ProductFeedSalesSnapshot>(stateKey) is { } existing)
        {
            return existing;
        }

        var cutoffUtc = runContext.GeneratedAtUtc.AddDays(-clampedDays);

        List<(Guid ProductId, int Quantity, decimal UnitRevenue)> rows;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var rawRows = await scope.ExecuteWithContextAsync(async db =>
            {
                var feedStoreId = runContext.Feed?.StoreId;
                var isDefaultStoreFeed = false;
                if (feedStoreId.HasValue && feedStoreId.Value != Guid.Empty)
                {
                    isDefaultStoreFeed = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.Id == feedStoreId.Value)
                        .Select(s => s.IsDefault)
                        .FirstOrDefaultAsync(cancellationToken);
                }
                else
                {
                    var defaultStoreId = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => (Guid?)s.Id)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (defaultStoreId.HasValue && defaultStoreId.Value != Guid.Empty)
                    {
                        feedStoreId = defaultStoreId.Value;
                        isDefaultStoreFeed = true;
                    }
                }

                var query = db.LineItems
                    .AsNoTracking()
                    .Where(li => li.LineItemType == LineItemType.Product
                              && li.ProductId != null
                              && li.Order != null
                              && li.Order.Invoice != null
                              && !li.Order.Invoice.IsDeleted
                              && !li.Order.Invoice.IsCancelled
                              && li.Order.Status != OrderStatus.Cancelled
                              && li.Order.DateCreated >= cutoffUtc);

                if (feedStoreId.HasValue && feedStoreId.Value != Guid.Empty)
                {
                    var targetStoreId = feedStoreId.Value;
                    query = isDefaultStoreFeed
                        ? query.Where(li => li.Order!.Invoice!.StoreId == null ||
                                            li.Order.Invoice.StoreId == Guid.Empty ||
                                            li.Order.Invoice.StoreId == targetStoreId)
                        : query.Where(li => li.Order!.Invoice!.StoreId == targetStoreId);
                }
                else
                {
                    query = query.Where(li => li.Order!.Invoice!.StoreId == null ||
                                              li.Order.Invoice.StoreId == Guid.Empty);
                }

                return await query
                    .Select(li => new
                    {
                        ProductId = li.ProductId!.Value,
                        li.Quantity,
                        UnitAmount = li.AmountInStoreCurrency ?? li.Amount
                    })
                    .ToListAsync(cancellationToken);
            }) ?? [];
            scope.Complete();

            rows = rawRows.Select(r => (r.ProductId, r.Quantity, r.UnitAmount)).ToList();
        }

        var aggregated = rows
            .GroupBy(r => r.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                Units = g.Sum(x => Math.Max(0, x.Quantity)),
                Revenue = g.Sum(x => Math.Max(0, x.Quantity) * x.UnitRevenue)
            })
            .Where(x => x.Units > 0)
            .ToList();

        var unitsRanked = aggregated
            .OrderByDescending(x => x.Units)
            .ThenByDescending(x => x.Revenue)
            .ThenBy(x => x.ProductId)
            .Select((x, index) => (x.ProductId, Rank: index + 1))
            .ToDictionary(x => x.ProductId, x => x.Rank);

        var revenueRanked = aggregated
            .OrderByDescending(x => x.Revenue)
            .ThenByDescending(x => x.Units)
            .ThenBy(x => x.ProductId)
            .Select((x, index) => (x.ProductId, Rank: index + 1))
            .ToDictionary(x => x.ProductId, x => x.Rank);

        var metrics = aggregated.ToDictionary(
            x => x.ProductId,
            x => new ProductSalesMetric(
                x.Units,
                x.Revenue,
                unitsRanked[x.ProductId],
                revenueRanked[x.ProductId]));

        var snapshot = new ProductFeedSalesSnapshot
        {
            ByProductId = metrics,
            TotalRankedByUnits = unitsRanked.Count,
            TotalRankedByRevenue = revenueRanked.Count
        };

        runContext.SetState(stateKey, snapshot);
        return snapshot;
    }

    public static int ParseDaysArg(IReadOnlyDictionary<string, string> args, int defaultDays = 30)
    {
        if (args.TryGetValue("days", out var raw) &&
            int.TryParse(raw, out var parsed) &&
            parsed > 0)
        {
            return Math.Clamp(parsed, 1, 3650);
        }

        return defaultDays;
    }
}
