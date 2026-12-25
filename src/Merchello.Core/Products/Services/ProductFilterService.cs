using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public class ProductFilterService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductFilterGroupFactory productFilterGroupFactory,
    ProductFilterFactory productFilterFactory,
    ILogger<ProductFilterService> logger,
    IMerchelloNotificationPublisher? notificationPublisher = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICacheService? cacheService = null) : IProductFilterService
{
    public async Task<List<ProductFilterGroup>> GetFilterGroups(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductFilterGroups
                .Include(fg => fg.Filters)
                .OrderBy(fg => fg.SortOrder)
                .AsNoTracking()
                .ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets filter groups containing only filters that have products in the specified collection.
    /// Empty groups (with no relevant filters) are excluded.
    /// </summary>
    public async Task<List<ProductFilterGroup>> GetFilterGroupsForCollection(Guid collectionId, CancellationToken cancellationToken = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Get all filter IDs that have products in this collection (scoped to active store catalog)
            IQueryable<Product> productsQuery = db.Products
                .Where(p => p.ProductRoot.Collections.Any(c => c.Id == collectionId))
                .Where(p => p.AvailableForPurchase && p.CanPurchase);

            if (allowedProductRootIds != null)
            {
                productsQuery = productsQuery.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
            }

            var relevantFilterIds = await productsQuery
                .SelectMany(p => p.Filters)
                .Select(f => f.Id)
                .Distinct()
                .ToListAsync(cancellationToken);

            if (relevantFilterIds.Count == 0)
                return [];

            // Get filter groups with their filters
            var groups = await db.ProductFilterGroups
                .Include(g => g.Filters)
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            // Filter to only include relevant filters and remove empty groups
            foreach (var group in groups)
            {
                group.Filters = group.Filters
                    .Where(f => relevantFilterIds.Contains(f.Id))
                    .OrderBy(f => f.SortOrder)
                    .ToList();
            }

            return groups
                .Where(g => g.Filters.Any())
                .OrderBy(g => g.SortOrder)
                .ToList();
        });
        scope.Complete();
        return result;
    }

    public async Task<CrudResult<ProductFilterGroup>> CreateFilterGroup(
        string name,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductFilterGroup>();

        var filterGroup = productFilterGroupFactory.Create(name);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            db.ProductFilterGroups.Add(filterGroup);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            return true;
        });
        scope.Complete();

        result.ResultObject = filterGroup;
        return result;
    }

    /// <summary>
    /// Creates a new product filter within a filter group
    /// </summary>
    public async Task<CrudResult<ProductFilter>> CreateFilter(
        CreateFilterParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductFilter>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);

        if (!ProductInputValidation.TryNormalizeCssHexColor(parameters.HexColour, out var normalizedHexColour))
        {
            result.AddErrorMessage($"Hex colour \"{parameters.HexColour}\" must be a valid CSS hex colour (e.g. #fff or #ff0000).");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            // Get the current filter count for sort order
            var filterCount = await db.ProductFilters
                .CountAsync(f => f.ProductFilterGroupId == parameters.FilterGroupId, cancellationToken);

            // Verify filter group exists
            var filterGroupExists = await db.ProductFilterGroups
                .AnyAsync(fg => fg.Id == parameters.FilterGroupId, cancellationToken);

            if (!filterGroupExists)
            {
                result.AddErrorMessage("Filter group with ID " + parameters.FilterGroupId + " not found");
                return false;
            }

            var filter = productFilterFactory.Create(
                parameters.Name,
                parameters.FilterGroupId,
                filterCount,
                normalizedHexColour,
                parameters.Image);

            db.ProductFilters.Add(filter);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

            result.ResultObject = filter;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Gets a single filter group by ID
    /// </summary>
    public async Task<ProductFilterGroup?> GetFilterGroup(Guid filterGroupId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductFilterGroups
                .AsNoTracking()
                .Include(fg => fg.Filters)
                .FirstOrDefaultAsync(fg => fg.Id == filterGroupId, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Updates a filter group
    /// </summary>
    public async Task<CrudResult<ProductFilterGroup>> UpdateFilterGroup(
        Guid filterGroupId,
        string? name,
        int? sortOrder,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductFilterGroup>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var filterGroup = await db.ProductFilterGroups
                .Include(fg => fg.Filters)
                .FirstOrDefaultAsync(fg => fg.Id == filterGroupId, cancellationToken);

            if (filterGroup == null)
            {
                result.AddErrorMessage($"Filter group with ID {filterGroupId} not found");
                return false;
            }

            if (name != null) filterGroup.Name = name;
            if (sortOrder.HasValue) filterGroup.SortOrder = sortOrder.Value;

            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            result.ResultObject = filterGroup;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Deletes a filter group and all its filters
    /// </summary>
    public async Task<CrudResult<bool>> DeleteFilterGroup(Guid filterGroupId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var filterGroup = await db.ProductFilterGroups
                .Include(fg => fg.Filters)
                .FirstOrDefaultAsync(fg => fg.Id == filterGroupId, cancellationToken);

            if (filterGroup == null)
            {
                result.AddErrorMessage($"Filter group with ID {filterGroupId} not found");
                return false;
            }

            // Remove all filters in the group first
            db.ProductFilters.RemoveRange(filterGroup.Filters);
            db.ProductFilterGroups.Remove(filterGroup);

            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            result.ResultObject = true;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Reorders filter groups by setting their sort order based on the provided ordered list of IDs
    /// </summary>
    public async Task<CrudResult<bool>> ReorderFilterGroups(List<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);
        var idList = orderedIds.Distinct().ToList();

        if (idList.Count == 0)
        {
            result.AddErrorMessage("No filter group IDs were provided for reordering.");
            return result;
        }

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var filterGroups = await db.ProductFilterGroups
                    .Where(fg => idList.Contains(fg.Id))
                    .ToListAsync(cancellationToken);

                if (filterGroups.Count == 0)
                {
                    result.AddErrorMessage("No matching filter groups were found for reordering.");
                    return false;
                }

                for (var i = 0; i < idList.Count; i++)
                {
                    var filterGroup = filterGroups.FirstOrDefault(fg => fg.Id == idList[i]);
                    if (filterGroup != null)
                    {
                        filterGroup.SortOrder = i;
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                result.ResultObject = true;
                return true;
            });
            scope.Complete();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Failed to reorder filter groups.");
            result.AddErrorMessage("Failed to reorder filter groups due to a database update error.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while reordering filter groups.");
            result.AddErrorMessage("An unexpected error occurred while reordering filter groups.");
        }

        return result;
    }

    /// <summary>
    /// Gets a single filter by ID
    /// </summary>
    public async Task<ProductFilter?> GetFilter(Guid filterId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductFilters
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.Id == filterId, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Updates a filter
    /// </summary>
    public async Task<CrudResult<ProductFilter>> UpdateFilter(
        UpdateFilterParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductFilter>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);

        string? normalizedHexColour = null;
        if (parameters.HexColour != null &&
            !ProductInputValidation.TryNormalizeCssHexColor(parameters.HexColour, out normalizedHexColour))
        {
            result.AddErrorMessage($"Hex colour \"{parameters.HexColour}\" must be a valid CSS hex colour (e.g. #fff or #ff0000).");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var filter = await db.ProductFilters
                .FirstOrDefaultAsync(f => f.Id == parameters.FilterId, cancellationToken);

            if (filter == null)
            {
                result.AddErrorMessage("Filter with ID " + parameters.FilterId + " not found");
                return false;
            }

            if (parameters.Name != null) filter.Name = parameters.Name;
            if (parameters.HexColour != null) filter.HexColour = normalizedHexColour;
            if (parameters.Image.HasValue) filter.Image = parameters.Image.Value == Guid.Empty ? null : parameters.Image.Value;
            if (parameters.SortOrder.HasValue) filter.SortOrder = parameters.SortOrder.Value;

            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            result.ResultObject = filter;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Deletes a filter
    /// </summary>
    public async Task<CrudResult<bool>> DeleteFilter(Guid filterId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var filter = await db.ProductFilters
                .FirstOrDefaultAsync(f => f.Id == filterId, cancellationToken);

            if (filter == null)
            {
                result.AddErrorMessage($"Filter with ID {filterId} not found");
                return false;
            }

            db.ProductFilters.Remove(filter);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            result.ResultObject = true;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Reorders filters within a group by setting their sort order based on the provided ordered list of IDs
    /// </summary>
    public async Task<CrudResult<bool>> ReorderFilters(Guid filterGroupId, List<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);
        var idList = orderedIds.Distinct().ToList();

        if (idList.Count == 0)
        {
            result.AddErrorMessage("No filter IDs were provided for reordering.");
            return result;
        }

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var filters = await db.ProductFilters
                    .Where(f => f.ProductFilterGroupId == filterGroupId && idList.Contains(f.Id))
                    .ToListAsync(cancellationToken);

                if (filters.Count == 0)
                {
                    result.AddErrorMessage("No matching filters were found for reordering.");
                    return false;
                }

                for (var i = 0; i < idList.Count; i++)
                {
                    var filter = filters.FirstOrDefault(f => f.Id == idList[i]);
                    if (filter != null)
                    {
                        filter.SortOrder = i;
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                result.ResultObject = true;
                return true;
            });
            scope.Complete();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Failed to reorder filters for group {FilterGroupId}.", filterGroupId);
            result.AddErrorMessage("Failed to reorder filters due to a database update error.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while reordering filters for group {FilterGroupId}.", filterGroupId);
            result.AddErrorMessage("An unexpected error occurred while reordering filters.");
        }

        return result;
    }

    /// <summary>
    /// Assigns filters to a product, replacing any existing filter assignments
    /// </summary>
    public async Task<CrudResult<bool>> AssignFiltersToProduct(Guid productId, List<Guid> filterIds, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        Guid? productRootId = null;
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            result.AddErrorMessage($"Product with ID {productId} not found");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var product = await db.Products
                    .Include(p => p.Filters)
                    .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

                if (product == null ||
                    (allowedProductRootIds != null && !allowedProductRootIds.Contains(product.ProductRootId)))
                {
                    result.AddErrorMessage($"Product with ID {productId} not found");
                    return false;
                }

                productRootId = product.ProductRootId;

                // Get the filters to assign
                var filtersToAssign = await db.ProductFilters
                    .Where(f => filterIds.Contains(f.Id))
                    .ToListAsync(cancellationToken);

                // Clear existing and add new assignments
                product.Filters.Clear();
                foreach (var filter in filtersToAssign)
                {
                    product.Filters.Add(filter);
                }

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                result.ResultObject = result.Success;
                return result.Success;
            });
            scope.Complete();
        }

        if (result.Success && productRootId.HasValue && notificationPublisher != null)
        {
            ProductRoot? savedRoot;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                savedRoot = await readScope.ExecuteWithContextAsync(async db =>
                    await db.RootProducts
                        .AsNoTracking()
                        .Include(pr => pr.Products)
                        .FirstOrDefaultAsync(pr => pr.Id == productRootId.Value, CancellationToken.None));
                readScope.Complete();
            }

            if (savedRoot != null)
            {
                await notificationPublisher.PublishAsync(
                    new ProductSavedNotification(savedRoot),
                    CancellationToken.None);
            }
        }

        return result;
    }

    /// <summary>
    /// Gets all filters assigned to a product
    /// </summary>
    public async Task<List<ProductFilter>> GetFiltersForProduct(Guid productId, CancellationToken cancellationToken = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var product = await db.Products
                .AsNoTracking()
                .Include(p => p.Filters)
                .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

            if (product == null ||
                (allowedProductRootIds != null && !allowedProductRootIds.Contains(product.ProductRootId)))
            {
                return [];
            }

            return product.Filters.ToList();
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets filter groups by their IDs for batch loading (used by value converters).
    /// </summary>
    public async Task<List<ProductFilterGroup>> GetFilterGroupsByIds(IEnumerable<Guid> filterGroupIds, CancellationToken cancellationToken = default)
    {
        var idList = filterGroupIds.Distinct().ToList();
        if (idList.Count == 0) return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            if (idList.Count <= 500)
            {
                return await db.ProductFilterGroups
                    .AsNoTracking()
                    .Include(g => g.Filters)
                    .Where(g => idList.Contains(g.Id))
                    .ToListAsync(cancellationToken);
            }

            List<ProductFilterGroup> loaded = [];
            foreach (var chunk in idList.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProductFilterGroups
                    .AsNoTracking()
                    .Include(g => g.Filters)
                    .Where(g => chunkIds.Contains(g.Id))
                    .ToListAsync(cancellationToken);
                loaded.AddRange(batch);
            }

            return loaded;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets filters by their IDs for batch loading (used by value converters).
    /// </summary>
    public async Task<List<ProductFilter>> GetFiltersByIds(IEnumerable<Guid> filterIds, CancellationToken cancellationToken = default)
    {
        var idList = filterIds.Distinct().ToList();
        if (idList.Count == 0) return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            if (idList.Count <= 500)
            {
                return await db.ProductFilters
                    .AsNoTracking()
                    .Include(f => f.ParentGroup)
                    .Where(f => idList.Contains(f.Id))
                    .ToListAsync(cancellationToken);
            }

            List<ProductFilter> loaded = [];
            foreach (var chunk in idList.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProductFilters
                    .AsNoTracking()
                    .Include(f => f.ParentGroup)
                    .Where(f => chunkIds.Contains(f.Id))
                    .ToListAsync(cancellationToken);
                loaded.AddRange(batch);
            }

            return loaded;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets product counts per filter ID using a lightweight database aggregation query.
    /// </summary>
    public async Task<Dictionary<Guid, int>> GetProductCountsForFiltersAsync(
        IEnumerable<Guid> filterIds,
        CancellationToken cancellationToken = default)
    {
        var idList = filterIds.Distinct().ToList();
        if (idList.Count == 0)
        {
            return [];
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return idList.ToDictionary(id => id, _ => 0);
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var counts = await scope.ExecuteWithContextAsync(async db =>
        {
            Dictionary<Guid, int> totals = [];
            foreach (var chunk in idList.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = allowedProductRootIds != null
                    ? await db.ProductFilters
                        .AsNoTracking()
                        .Where(f => chunkIds.Contains(f.Id))
                        .Select(f => new { f.Id, Count = f.Products.Count(p => allowedProductRootIds.Contains(p.ProductRootId)) })
                        .ToListAsync(cancellationToken)
                    : await db.ProductFilters
                        .AsNoTracking()
                        .Where(f => chunkIds.Contains(f.Id))
                        .Select(f => new { f.Id, Count = f.Products.Count })
                        .ToListAsync(cancellationToken);

                foreach (var row in batch)
                {
                    totals[row.Id] = row.Count;
                }
            }

            return totals;
        });
        scope.Complete();
        return counts;
    }

    /// <inheritdoc />
    public async Task<ProductRootFiltersSummaryDto?> GetProductRootFilterSummaryAsync(
        Guid productRootId,
        CancellationToken cancellationToken = default)
    {
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds != null && !allowedProductRootIds.Contains(productRootId))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var summary = await scope.ExecuteWithContextAsync(async db =>
        {
            var rootExists = await db.RootProducts
                .AsNoTracking()
                .AnyAsync(pr => pr.Id == productRootId, cancellationToken);
            if (!rootExists)
            {
                return null;
            }

            var variantFilters = await db.Products
                .AsNoTracking()
                .Where(p => p.ProductRootId == productRootId)
                .Select(p => new
                {
                    p.Id,
                    FilterIds = p.Filters.Select(f => f.Id).ToList()
                })
                .ToListAsync(cancellationToken);

            var countsByFilter = new Dictionary<Guid, int>();
            foreach (var variant in variantFilters)
            {
                foreach (var filterId in variant.FilterIds.Distinct())
                {
                    countsByFilter[filterId] = countsByFilter.GetValueOrDefault(filterId) + 1;
                }
            }

            return new ProductRootFiltersSummaryDto
            {
                ProductRootId = productRootId,
                TotalVariantCount = variantFilters.Count,
                FilterAssignments = countsByFilter
                    .Select(kvp => new ProductRootFilterAssignmentDto
                    {
                        FilterId = kvp.Key,
                        AssignedVariantCount = kvp.Value
                    })
                    .ToList()
            };
        });
        scope.Complete();
        return summary;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> BatchUpdateProductRootFiltersAsync(
        BatchUpdateProductRootFiltersParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);
        if (allowedProductRootIds != null && !allowedProductRootIds.Contains(parameters.ProductRootId))
        {
            result.AddErrorMessage($"Product with ID {parameters.ProductRootId} not found");
            return result;
        }

        var addIds = (parameters.AddFilterIds ?? []).Distinct().ToList();
        var removeSet = (parameters.RemoveFilterIds ?? []).Distinct().ToHashSet();
        // If a filter appears in both lists, remove wins deterministically rather than oscillating
        addIds = addIds.Where(id => !removeSet.Contains(id)).ToList();

        var targetVariantIds = parameters.VariantIds is { Count: > 0 }
            ? parameters.VariantIds.Distinct().ToHashSet()
            : null;

        var anyChanges = false;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var rootExists = await db.RootProducts
                    .AsNoTracking()
                    .AnyAsync(pr => pr.Id == parameters.ProductRootId, cancellationToken);
                if (!rootExists)
                {
                    result.AddErrorMessage($"Product with ID {parameters.ProductRootId} not found");
                    return false;
                }

                if (addIds.Count == 0 && removeSet.Count == 0)
                {
                    result.ResultObject = true;
                    return true;
                }

                var variantsQuery = db.Products
                    .Include(p => p.Filters)
                    .Where(p => p.ProductRootId == parameters.ProductRootId);

                if (targetVariantIds != null)
                {
                    variantsQuery = variantsQuery.Where(p => targetVariantIds.Contains(p.Id));
                }

                var variants = await variantsQuery.ToListAsync(cancellationToken);
                if (variants.Count == 0)
                {
                    result.ResultObject = true;
                    return true;
                }

                var filtersToAdd = addIds.Count > 0
                    ? await db.ProductFilters
                        .Where(f => addIds.Contains(f.Id))
                        .ToListAsync(cancellationToken)
                    : [];

                foreach (var variant in variants)
                {
                    if (removeSet.Count > 0)
                    {
                        var toRemove = variant.Filters.Where(f => removeSet.Contains(f.Id)).ToList();
                        foreach (var filter in toRemove)
                        {
                            variant.Filters.Remove(filter);
                            anyChanges = true;
                        }
                    }

                    if (filtersToAdd.Count > 0)
                    {
                        var existingIds = variant.Filters.Select(f => f.Id).ToHashSet();
                        foreach (var filter in filtersToAdd)
                        {
                            if (existingIds.Add(filter.Id))
                            {
                                variant.Filters.Add(filter);
                                anyChanges = true;
                            }
                        }
                    }
                }

                if (anyChanges)
                {
                    await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                }

                result.ResultObject = result.Success;
                return result.Success;
            });

            if (ok)
            {
                scope.Complete();
            }
        }

        if (result.Success && anyChanges && notificationPublisher != null)
        {
            ProductRoot? savedRoot;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                savedRoot = await readScope.ExecuteWithContextAsync(async db =>
                    await db.RootProducts
                        .AsNoTracking()
                        .Include(pr => pr.Products)
                        .FirstOrDefaultAsync(pr => pr.Id == parameters.ProductRootId, CancellationToken.None));
                readScope.Complete();
            }

            if (savedRoot != null)
            {
                await notificationPublisher.PublishAsync(
                    new ProductSavedNotification(savedRoot),
                    CancellationToken.None);
            }
        }

        return result;
    }
}
