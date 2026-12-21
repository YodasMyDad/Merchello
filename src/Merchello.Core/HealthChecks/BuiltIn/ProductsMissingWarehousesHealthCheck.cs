using Merchello.Core.Data;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.HealthChecks.BuiltIn;

public class ProductsMissingWarehousesHealthCheck(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IHealthCheck
{
    private const int MaxInClauseBatchSize = 500;
    public HealthCheckMetadata Metadata => new()
    {
        Alias = "products-missing-warehouses",
        Name = "Products Missing Warehouses",
        Description = "Physical products that have no warehouse assigned cannot be shipped or have stock tracked.",
        Icon = "icon-box",
        SortOrder = 100,
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

        int count;
        if (allowedProductRootIds is { Count: 0 })
        {
            count = 0;
        }
        else
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                count = await scope.ExecuteWithContextAsync(async db =>
                {
                    if ((allowedProductRootIds == null || allowedProductRootIds.Count <= MaxInClauseBatchSize) &&
                        (allowedWarehouseIds == null || allowedWarehouseIds.Count <= MaxInClauseBatchSize))
                    {
                        var query = db.RootProducts
                            .AsNoTracking()
                            .Where(pr => !pr.IsDigitalProduct);

                        if (allowedProductRootIds != null)
                        {
                            query = query.Where(pr => allowedProductRootIds.Contains(pr.Id));
                        }

                        query = allowedWarehouseIds == null
                            ? query.Where(pr => !pr.ProductRootWarehouses.Any())
                            : allowedWarehouseIds.Count == 0
                                ? query
                                : query.Where(pr => !pr.ProductRootWarehouses.Any(prw => allowedWarehouseIds.Contains(prw.WarehouseId)));

                        return await query.CountAsync(ct);
                    }

                    var rows = await db.RootProducts
                        .AsNoTracking()
                        .Where(pr => !pr.IsDigitalProduct)
                        .Select(pr => new
                        {
                            pr.Id,
                            WarehouseIds = pr.ProductRootWarehouses.Select(prw => prw.WarehouseId).ToList(),
                        })
                        .ToListAsync(ct);

                    return rows.Count(r =>
                        (allowedProductRootIds == null || allowedProductRootIds.Contains(r.Id)) &&
                        (allowedWarehouseIds == null
                            ? r.WarehouseIds.Count == 0
                            : !r.WarehouseIds.Any(allowedWarehouseIds.Contains)));
                });
                scope.Complete();
            }
        }

        var isSimpleMode = storeSettingsService != null &&
            (await storeSettingsService.GetRuntimeSettingsAsync(ct)).IsSimpleMode;

        if (count == 0)
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = isSimpleMode
                    ? "All physical products are linked to your store's shipping location."
                    : "All physical products have a warehouse assigned.",
            };
        }

        return new HealthCheckResult
        {
            Status = HealthCheckStatus.Error,
            Summary = isSimpleMode
                ? $"{count} physical product{(count == 1 ? "" : "s")} missing a shipping location."
                : $"{count} physical product{(count == 1 ? "" : "s")} without a warehouse.",
            AffectedCount = count,
        };
    }

    public async Task<HealthCheckDetailPage> GetDetailPageAsync(int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var skipLong = (long)(page - 1) * pageSize;

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new HealthCheckDetailPage
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0,
            };
        }

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var (items, totalCount) = await scope.ExecuteWithContextAsync(async db =>
        {
            if ((allowedProductRootIds == null || allowedProductRootIds.Count <= MaxInClauseBatchSize) &&
                (allowedWarehouseIds == null || allowedWarehouseIds.Count <= MaxInClauseBatchSize))
            {
                var query = db.RootProducts
                    .AsNoTracking()
                    .Where(pr => !pr.IsDigitalProduct);

                if (allowedProductRootIds != null)
                {
                    query = query.Where(pr => allowedProductRootIds.Contains(pr.Id));
                }

                query = allowedWarehouseIds == null
                    ? query.Where(pr => !pr.ProductRootWarehouses.Any())
                    : allowedWarehouseIds.Count == 0
                        ? query
                        : query.Where(pr => !pr.ProductRootWarehouses.Any(prw => allowedWarehouseIds.Contains(prw.WarehouseId)));

                var ordered = query
                    .OrderBy(pr => pr.RootName)
                    .ThenBy(pr => pr.Id);

                var total = await ordered.CountAsync(ct);
                if (skipLong >= total)
                {
                    return (new List<HealthCheckDetailItem>(), total);
                }

                var results = await ordered
                    .Skip((int)skipLong)
                    .Take(pageSize)
                    .Select(pr => new HealthCheckDetailItem
                    {
                        Id = pr.Id.ToString(),
                        Name = pr.RootName ?? "Unnamed product",
                        EditPath = $"section/merchello/workspace/merchello-products/edit/products/{pr.Id}",
                    })
                    .ToListAsync(ct);

                return (results, total);
            }

            var paged = new List<HealthCheckDetailItem>(pageSize);
            var filteredTotal = 0;
            var offset = 0;

            while (true)
            {
                var chunk = await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => !pr.IsDigitalProduct)
                    .OrderBy(pr => pr.RootName)
                    .ThenBy(pr => pr.Id)
                    .Skip(offset)
                    .Take(MaxInClauseBatchSize)
                    .Select(pr => new
                    {
                        pr.Id,
                        pr.RootName,
                        WarehouseIds = pr.ProductRootWarehouses.Select(prw => prw.WarehouseId).ToList(),
                    })
                    .ToListAsync(ct);

                if (chunk.Count == 0)
                {
                    break;
                }

                offset += chunk.Count;

                foreach (var r in chunk)
                {
                    if ((allowedProductRootIds != null && !allowedProductRootIds.Contains(r.Id)) ||
                        (allowedWarehouseIds == null
                            ? r.WarehouseIds.Count != 0
                            : r.WarehouseIds.Any(allowedWarehouseIds.Contains)))
                    {
                        continue;
                    }

                    if (filteredTotal >= skipLong && paged.Count < pageSize)
                    {
                        paged.Add(new HealthCheckDetailItem
                        {
                            Id = r.Id.ToString(),
                            Name = r.RootName ?? "Unnamed product",
                            EditPath = $"section/merchello/workspace/merchello-products/edit/products/{r.Id}",
                        });
                    }

                    filteredTotal++;
                }

                if (chunk.Count < MaxInClauseBatchSize)
                {
                    break;
                }
            }

            return (paged, filteredTotal);
        });
        scope.Complete();

        return new HealthCheckDetailPage
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalItems = totalCount,
            TotalPages = (int)Math.Ceiling((double)totalCount / pageSize),
        };
    }
}
