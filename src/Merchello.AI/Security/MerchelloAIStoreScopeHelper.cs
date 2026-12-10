using Merchello.Core.Data;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.AI.Security;

/// <summary>
/// Enforces active-store catalog (<c>RestrictCatalogToAssignedProducts</c>) and warehouse
/// (<c>RestrictWarehousesToAssigned</c>) allow-lists across <c>Merchello.AI</c> tools.
/// </summary>
internal static class MerchelloAIStoreScopeHelper
{
    internal static async Task<HashSet<Guid>?> GetAllowedProductRootIdsAsync(
        IServiceProvider scopedServices,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (storeContext is null || multiStoreService is null || storeContext.IsAllStoresScope || storeContext.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        return await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, cancellationToken);
    }

    internal static async Task<HashSet<Guid>?> GetAllowedWarehouseIdsAsync(
        IServiceProvider scopedServices,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (storeContext is null || multiStoreService is null || storeContext.IsAllStoresScope || storeContext.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        return await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, cancellationToken);
    }

    internal static async Task<int> GetScopedProductCountAsync(
        IServiceProvider scopedServices,
        IProductService productService,
        CancellationToken cancellationToken)
    {
        var allowedProductRootIds = await GetAllowedProductRootIdsAsync(scopedServices, cancellationToken);
        if (allowedProductRootIds is null)
        {
            return await productService.GetProductCountAsync(cancellationToken);
        }

        if (allowedProductRootIds.Count == 0)
        {
            return 0;
        }

        var efCoreScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efCoreScopeProvider is null)
        {
            return await productService.GetProductCountAsync(cancellationToken);
        }

        var total = 0;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                foreach (var chunk in allowedProductRootIds.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    total += await db.Products
                        .AsNoTracking()
                        .CountAsync(p => chunkIds.Contains(p.ProductRootId), cancellationToken);
                }

                return true;
            });
            scope.Complete();
        }

        return total;
    }

    internal static async Task<List<WarehouseInventoryItem>> GetScopedLowStockProductsAsync(
        IServiceProvider scopedServices,
        IWarehouseService warehouseService,
        Guid? requestedWarehouseId,
        CancellationToken cancellationToken)
    {
        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(scopedServices, cancellationToken);
        var allowedProductRootIds = await GetAllowedProductRootIdsAsync(scopedServices, cancellationToken);

        List<WarehouseInventoryItem> items;
        if (allowedWarehouseIds is not null)
        {
            if (requestedWarehouseId.HasValue)
            {
                items = allowedWarehouseIds.Contains(requestedWarehouseId.Value)
                    ? await warehouseService.GetLowStockProducts(requestedWarehouseId.Value, cancellationToken)
                    : [];
            }
            else if (allowedWarehouseIds.Count == 0)
            {
                items = [];
            }
            else
            {
                items = [];
                foreach (var allowedWhId in allowedWarehouseIds)
                {
                    var warehouseItems = await warehouseService.GetLowStockProducts(allowedWhId, cancellationToken);
                    items.AddRange(warehouseItems);
                }
            }
        }
        else
        {
            items = await warehouseService.GetLowStockProducts(requestedWarehouseId, cancellationToken);
        }

        if (allowedProductRootIds is null || items.Count == 0)
        {
            return items;
        }

        if (allowedProductRootIds.Count == 0)
        {
            return [];
        }

        var efCoreScopeProvider = scopedServices.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (efCoreScopeProvider is null)
        {
            return items;
        }

        var productIds = items.Select(i => i.ProductId).Distinct().ToList();
        var allowedProductIds = new HashSet<Guid>();
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                foreach (var chunk in productIds.Chunk(500))
                {
                    var chunkIds = chunk.ToList();
                    var matched = await db.Products
                        .AsNoTracking()
                        .Where(p => chunkIds.Contains(p.Id) && allowedProductRootIds.Contains(p.ProductRootId))
                        .Select(p => p.Id)
                        .ToListAsync(cancellationToken);
                    foreach (var id in matched)
                    {
                        allowedProductIds.Add(id);
                    }
                }

                return true;
            });
            scope.Complete();
        }

        return items.Where(i => allowedProductIds.Contains(i.ProductId)).ToList();
    }
}
