using Merchello.Core.Data;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.HealthChecks.BuiltIn;

public class ProductsMissingImagesHealthCheck(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IHealthCheck
{
    private const int MaxInClauseBatchSize = 500;

    public HealthCheckMetadata Metadata => new()
    {
        Alias = "products-missing-images",
        Name = "Products Missing Images",
        Description = "Products without any images may display poorly on the storefront.",
        Icon = "icon-picture",
        SortOrder = 300,
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "All products have at least one image.",
            };
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
        {
            // RootImages and Images are JSON columns (value-converted List<string>),
            // so we cannot filter on .Count in SQL. Load the columns and filter in memory.
            var roots = await db.RootProducts
                .AsNoTracking()
                .Select(pr => new { pr.Id, pr.RootImages })
                .ToListAsync(ct);

            var noImageRootIds = roots
                .Where(r => (allowedProductRootIds == null || allowedProductRootIds.Contains(r.Id)) &&
                            r.RootImages.Count == 0)
                .Select(r => r.Id)
                .ToHashSet();

            if (noImageRootIds.Count == 0) return 0;

            // Load variant images only for roots that have no root images (chunked for SQLite parameter limit safety)
            var rootsWithVariantImages = new HashSet<Guid>();
            foreach (var chunk in noImageRootIds.Chunk(MaxInClauseBatchSize))
            {
                var chunkIds = chunk.ToList();
                var variants = await db.Products
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.ProductRootId))
                    .Select(p => new { p.ProductRootId, p.Images })
                    .ToListAsync(ct);

                foreach (var v in variants)
                {
                    if (v.Images.Count > 0)
                    {
                        rootsWithVariantImages.Add(v.ProductRootId);
                    }
                }
            }

            return noImageRootIds.Count(id => !rootsWithVariantImages.Contains(id));
        });
        scope.Complete();

        if (count == 0)
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "All products have at least one image.",
            };
        }

        return new HealthCheckResult
        {
            Status = HealthCheckStatus.Warning,
            Summary = $"{count} product{(count == 1 ? "" : "s")} without any images.",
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

        using var scope = efCoreScopeProvider.CreateScope();
        var (items, totalCount) = await scope.ExecuteWithContextAsync(async db =>
        {
            var paged = new List<HealthCheckDetailItem>(pageSize);
            var total = 0;
            var offset = 0;

            // Stream roots in SQL-ordered chunks because RootImages/Images are JSON-serialized columns.
            while (true)
            {
                var chunk = await db.RootProducts
                    .AsNoTracking()
                    .OrderBy(pr => pr.RootName)
                    .ThenBy(pr => pr.Id)
                    .Skip(offset)
                    .Take(MaxInClauseBatchSize)
                    .Select(pr => new { pr.Id, pr.RootName, pr.RootImages })
                    .ToListAsync(ct);

                if (chunk.Count == 0)
                {
                    break;
                }

                offset += chunk.Count;

                var noImageRoots = chunk
                    .Where(r => (allowedProductRootIds == null || allowedProductRootIds.Contains(r.Id)) &&
                                r.RootImages.Count == 0)
                    .ToList();

                if (noImageRoots.Count > 0)
                {
                    var noImageRootIds = noImageRoots.Select(r => r.Id).ToList();
                    var variants = await db.Products
                        .AsNoTracking()
                        .Where(p => noImageRootIds.Contains(p.ProductRootId))
                        .Select(p => new { p.ProductRootId, p.Images })
                        .ToListAsync(ct);

                    var rootsWithVariantImages = new HashSet<Guid>();
                    foreach (var v in variants)
                    {
                        if (v.Images.Count > 0)
                        {
                            rootsWithVariantImages.Add(v.ProductRootId);
                        }
                    }

                    foreach (var root in noImageRoots)
                    {
                        if (rootsWithVariantImages.Contains(root.Id))
                        {
                            continue;
                        }

                        if (total >= skipLong && paged.Count < pageSize)
                        {
                            paged.Add(new HealthCheckDetailItem
                            {
                                Id = root.Id.ToString(),
                                Name = root.RootName ?? "Unnamed product",
                                EditPath = $"section/merchello/workspace/merchello-products/edit/products/{root.Id}",
                            });
                        }

                        total++;
                    }
                }

                if (chunk.Count < MaxInClauseBatchSize)
                {
                    break;
                }
            }

            return (paged, total);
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
