using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public class ProductTypeService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductTypeFactory productTypeFactory,
    SlugHelper slugHelper,
    ILogger<ProductTypeService> logger,
    ISmartCollectionService? smartCollectionService = null,
    ICacheService? cacheService = null) : IProductTypeService
{
    /// <summary>
    /// Creates a new ProductType with auto-generated slug alias
    /// </summary>
    public async Task<CrudResult<ProductType>> CreateProductType(
        string name,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductType>();
        ProductType? productType = null;
        using var scope = efCoreScopeProvider.CreateScope();

        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var alias = slugHelper.GenerateSlug(name);

            var existingType = await db.ProductTypes
                .FirstOrDefaultAsync(pt => pt.Alias == alias, cancellationToken);

            if (existingType != null)
            {
                result.AddErrorMessage($"A product type with alias '{alias}' already exists");
                return false;
            }

            productType = productTypeFactory.Create(name, alias);

            db.ProductTypes.Add(productType);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            return true;
        });

        scope.Complete();
        result.ResultObject = productType;
        return result;
    }

    /// <summary>
    /// Updates an existing ProductType
    /// </summary>
    public async Task<CrudResult<ProductType>> UpdateProductType(
        Guid id,
        string name,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductType>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);
        ProductType? productType = null;
        List<Guid> affectedProductRootIds = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                productType = await db.ProductTypes.FirstOrDefaultAsync(pt => pt.Id == id, cancellationToken);

                if (productType == null)
                {
                    result.AddErrorMessage("Product type not found");
                    return false;
                }

                var newAlias = slugHelper.GenerateSlug(name);

                var existingType = await db.ProductTypes
                    .FirstOrDefaultAsync(pt => pt.Alias == newAlias && pt.Id != id, cancellationToken);

                if (existingType != null)
                {
                    result.AddErrorMessage($"A product type with alias '{newAlias}' already exists");
                    return false;
                }

                productType.Name = name;
                productType.Alias = newAlias;

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (result.Success && smartCollectionService != null)
                {
                    affectedProductRootIds = await db.RootProducts
                        .AsNoTracking()
                        .Where(pr => pr.ProductTypeId == id)
                        .Select(pr => pr.Id)
                        .ToListAsync(cancellationToken);
                }

                return result.Success;
            });

            scope.Complete();
        }

        if (result.Success && smartCollectionService != null && affectedProductRootIds.Count > 0)
        {
            try
            {
                await smartCollectionService.RefreshAutomatedCollectionsForProductsAsync(
                    affectedProductRootIds,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Failed to refresh automated collections after updating ProductType {ProductTypeId}.",
                    id);
            }
        }

        result.ResultObject = productType;
        return result;
    }

    /// <summary>
    /// Deletes a ProductType if it's not in use by any products
    /// </summary>
    public async Task<CrudResult<bool>> DeleteProductType(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        await using var cacheReset = new CatalogCacheReset(cacheService, logger);
        using var scope = efCoreScopeProvider.CreateScope();

        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var productType = await db.ProductTypes
                .FirstOrDefaultAsync(pt => pt.Id == id, cancellationToken);

            if (productType == null)
            {
                result.AddErrorMessage("Product type not found");
                return false;
            }

            var assignedProductCount = await db.RootProducts
                .AsNoTracking()
                .CountAsync(pr => pr.ProductTypeId == id, cancellationToken);

            if (assignedProductCount > 0)
            {
                result.AddErrorMessage($"Cannot delete product type '{productType.Name}' because it is assigned to {assignedProductCount} product(s)");
                return false;
            }

            db.ProductTypes.Remove(productType);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            result.ResultObject = true;
            return true;
        });

        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets all product types
    /// </summary>
    public async Task<List<ProductType>> GetProductTypes(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductTypes.AsNoTracking().OrderBy(pt => pt.Name).ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Get multiple product types by their IDs
    /// </summary>
    public async Task<List<ProductType>> GetProductTypesByIds(IEnumerable<Guid> productTypeIds, CancellationToken cancellationToken = default)
    {
        var idList = productTypeIds.Distinct().ToList();
        if (idList.Count == 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            if (idList.Count <= 500)
            {
                return await db.ProductTypes
                    .AsNoTracking()
                    .Where(t => idList.Contains(t.Id))
                    .ToListAsync(cancellationToken);
            }

            List<ProductType> loaded = [];
            foreach (var chunk in idList.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.ProductTypes
                    .AsNoTracking()
                    .Where(t => chunkIds.Contains(t.Id))
                    .ToListAsync(cancellationToken);
                loaded.AddRange(batch);
            }

            return loaded;
        });
        scope.Complete();
        return result;
    }
}
