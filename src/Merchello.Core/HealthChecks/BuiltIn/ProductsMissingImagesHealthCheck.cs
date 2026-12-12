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
            // Load root images (JSON column) and filter in memory
            var roots = await db.RootProducts
                .AsNoTracking()
                .Select(pr => new { pr.Id, pr.RootName, pr.RootImages })
                .ToListAsync(ct);

            var noImageRoots = roots
                .Where(r => (allowedProductRootIds == null || allowedProductRootIds.Contains(r.Id)) &&
                            r.RootImages.Count == 0)
                .ToList();

            if (noImageRoots.Count == 0)
                return (new List<HealthCheckDetailItem>(), 0);

            var noImageRootIds = noImageRoots.Select(r => r.Id).ToHashSet();

            // Load variant images for those roots (chunked for SQLite parameter limit safety)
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

            var filtered = noImageRoots
                .Where(r => !rootsWithVariantImages.Contains(r.Id))
                .OrderBy(r => r.RootName)
                .ThenBy(r => r.Id)
                .ToList();

            var total = filtered.Count;
            if (skipLong >= total)
            {
                return (new List<HealthCheckDetailItem>(), total);
            }

            var paged = filtered
                .Skip((int)skipLong)
                .Take(pageSize)
                .Select(pr => new HealthCheckDetailItem
                {
                    Id = pr.Id.ToString(),
                    Name = pr.RootName ?? "Unnamed product",
                    EditPath = $"section/merchello/workspace/merchello-products/edit/products/{pr.Id}",
                })
                .ToList();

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
