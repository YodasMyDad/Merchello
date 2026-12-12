using Merchello.Core.Data;
using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.HealthChecks.BuiltIn;

public class OptionValuesMissingMediaHealthCheck(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IHealthCheck
{
    public HealthCheckMetadata Metadata => new()
    {
        Alias = "option-values-missing-media",
        Name = "Option Values Missing Images",
        Description = "Product options configured to display as images but some values are missing their image.",
        Icon = "icon-grid",
        SortOrder = 400,
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "All image-type option values have images assigned.",
            };
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var count = await scope.ExecuteWithContextAsync(async db =>
        {
            // ProductOptions is a JSON column (value-converted), so we cannot
            // filter on .Count in SQL. Load all roots with options and filter in memory.
            var roots = await db.RootProducts
                .AsNoTracking()
                .Select(pr => new { pr.Id, pr.ProductOptions })
                .ToListAsync(ct);

            return roots
                .Where(r => allowedProductRootIds == null || allowedProductRootIds.Contains(r.Id))
                .SelectMany(r => r.ProductOptions)
                .Where(o => string.Equals(o.OptionUiAlias, "image", StringComparison.OrdinalIgnoreCase))
                .SelectMany(o => o.ProductOptionValues)
                .Count(v => v.MediaKey == null);
        });
        scope.Complete();

        if (count == 0)
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "All image-type option values have images assigned.",
            };
        }

        return new HealthCheckResult
        {
            Status = HealthCheckStatus.Warning,
            Summary = $"{count} option value{(count == 1 ? "" : "s")} missing image{(count == 1 ? "" : "s")}.",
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
            // ProductOptions is a JSON column - load and filter in memory
            var roots = await db.RootProducts
                .AsNoTracking()
                .Select(pr => new
                {
                    pr.Id,
                    pr.RootName,
                    pr.ProductOptions,
                })
                .ToListAsync(ct);

            var allMissing = roots
                .Where(r => allowedProductRootIds == null || allowedProductRootIds.Contains(r.Id))
                .SelectMany(r => r.ProductOptions
                    .Where(o => string.Equals(o.OptionUiAlias, "image", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(o => o.ProductOptionValues
                        .Where(v => v.MediaKey == null)
                        .Select(v => new HealthCheckDetailItem
                        {
                            Id = $"{r.Id}:{o.Id}:{v.Id}",
                            Name = r.RootName ?? "Unnamed product",
                            Description = $"Option: {o.Name ?? "Unnamed"} | Value: {v.Name ?? "Unnamed"}",
                            EditPath = $"section/merchello/workspace/merchello-products/edit/products/{r.Id}",
                        })))
                .OrderBy(x => x.Name)
                .ThenBy(x => x.Description)
                .ThenBy(x => x.Id)
                .ToList();

            var total = allMissing.Count;
            if (skipLong >= total)
            {
                return (new List<HealthCheckDetailItem>(), total);
            }

            var paged = allMissing
                .Skip((int)skipLong)
                .Take(pageSize)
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
