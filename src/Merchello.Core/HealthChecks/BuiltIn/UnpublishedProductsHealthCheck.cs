using Merchello.Core.Data;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.HealthChecks.BuiltIn;

public class UnpublishedProductsHealthCheck(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IHealthCheck
{
    private const int MaxInClauseBatchSize = 500;
    public HealthCheckMetadata Metadata => new()
    {
        Alias = "unpublished-products",
        Name = "Unpublished Products",
        Description = "Products or variants that are not available for purchase or have purchasing disabled.",
        Icon = "icon-block",
        SortOrder = 200,
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "All products and variants are available for purchase.",
            };
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
        {
            if (allowedProductRootIds == null || allowedProductRootIds.Count <= MaxInClauseBatchSize)
            {
                var query = db.Products
                    .AsNoTracking()
                    .Where(p => !p.AvailableForPurchase || !p.CanPurchase);

                if (allowedProductRootIds != null)
                {
                    query = query.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
                }

                return await query.CountAsync(ct);
            }

            var rootIds = await db.Products
                .AsNoTracking()
                .Where(p => !p.AvailableForPurchase || !p.CanPurchase)
                .Select(p => p.ProductRootId)
                .ToListAsync(ct);

            return rootIds.Count(allowedProductRootIds.Contains);
        });
        scope.Complete();

        if (count == 0)
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "All products and variants are available for purchase.",
            };
        }

        return new HealthCheckResult
        {
            Status = HealthCheckStatus.Warning,
            Summary = $"{count} product{(count == 1 ? "" : "s")}/{(count == 1 ? "variant" : "variants")} not available for purchase.",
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
            if (allowedProductRootIds == null || allowedProductRootIds.Count <= MaxInClauseBatchSize)
            {
                var baseQuery = db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                    .Where(p => !p.AvailableForPurchase || !p.CanPurchase);

                if (allowedProductRootIds != null)
                {
                    baseQuery = baseQuery.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
                }

                var query = baseQuery
                    .OrderBy(p => p.ProductRoot!.RootName)
                    .ThenBy(p => p.Name)
                    .ThenBy(p => p.Id);

                var total = await query.CountAsync(ct);
                if (skipLong >= total)
                {
                    return (new List<HealthCheckDetailItem>(), total);
                }

                var results = await query
                    .Skip((int)skipLong)
                    .Take(pageSize)
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        RootName = p.ProductRoot!.RootName ?? "Unnamed",
                        VariantName = p.Name ?? "Default",
                        p.Sku,
                        p.AvailableForPurchase,
                        p.CanPurchase,
                    })
                    .ToListAsync(ct);

                var detail = results.Select(p =>
                {
                    var reasons = new List<string>();
                    if (!p.AvailableForPurchase) reasons.Add("Not visible on website");
                    if (!p.CanPurchase) reasons.Add("Purchase disabled");

                    return new HealthCheckDetailItem
                    {
                        Id = p.Id.ToString(),
                        Name = $"{p.RootName} - {p.VariantName}",
                        Description = $"SKU: {p.Sku ?? "N/A"} | {string.Join(", ", reasons)}",
                        EditPath = $"section/merchello/workspace/merchello-products/edit/products/{p.ProductRootId}/variant/{p.Id}",
                    };
                }).ToList();

                return (detail, total);
            }

            var pagedDetail = new List<HealthCheckDetailItem>(pageSize);
            var filteredTotal = 0;
            var offset = 0;

            while (true)
            {
                var chunk = await db.Products
                    .AsNoTracking()
                    .Where(p => !p.AvailableForPurchase || !p.CanPurchase)
                    .OrderBy(p => p.ProductRoot!.RootName)
                    .ThenBy(p => p.Name)
                    .ThenBy(p => p.Id)
                    .Skip(offset)
                    .Take(MaxInClauseBatchSize)
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        RootName = p.ProductRoot!.RootName ?? "Unnamed",
                        VariantName = p.Name ?? "Default",
                        p.Sku,
                        p.AvailableForPurchase,
                        p.CanPurchase,
                    })
                    .ToListAsync(ct);

                if (chunk.Count == 0)
                {
                    break;
                }

                offset += chunk.Count;

                foreach (var p in chunk)
                {
                    if (!allowedProductRootIds.Contains(p.ProductRootId))
                    {
                        continue;
                    }

                    if (filteredTotal >= skipLong && pagedDetail.Count < pageSize)
                    {
                        var reasons = new List<string>();
                        if (!p.AvailableForPurchase) reasons.Add("Not visible on website");
                        if (!p.CanPurchase) reasons.Add("Purchase disabled");

                        pagedDetail.Add(new HealthCheckDetailItem
                        {
                            Id = p.Id.ToString(),
                            Name = $"{p.RootName} - {p.VariantName}",
                            Description = $"SKU: {p.Sku ?? "N/A"} | {string.Join(", ", reasons)}",
                            EditPath = $"section/merchello/workspace/merchello-products/edit/products/{p.ProductRootId}/variant/{p.Id}",
                        });
                    }

                    filteredTotal++;
                }

                if (chunk.Count < MaxInClauseBatchSize)
                {
                    break;
                }
            }

            return (pagedDetail, filteredTotal);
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
