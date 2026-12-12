using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Handlers;

/// <summary>
/// Keeps the active <see cref="Providers.Interfaces.ISearchProvider"/> synchronized on product create/save/delete
/// and inventory mutation notifications (including parent <see cref="BundleFulfilmentMode.ExplodeComponents"/> bundles).
/// Catches and logs failures without ever rethrowing.
/// </summary>
[NotificationHandlerPriority(2150)]
public class SearchIndexNotificationHandler(
    IProductSearchService productSearchService,
    ILogger<SearchIndexNotificationHandler> logger,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) :
    INotificationAsyncHandler<ProductCreatedNotification>,
    INotificationAsyncHandler<ProductSavedNotification>,
    INotificationAsyncHandler<ProductDeletedNotification>,
    INotificationAsyncHandler<StockReservedNotification>,
    INotificationAsyncHandler<StockAllocatedNotification>,
    INotificationAsyncHandler<StockReleasedNotification>,
    INotificationAsyncHandler<StockAdjustedNotification>
{
    private const int MaxAncestorBundleDepth = 16;

    public async Task HandleAsync(ProductCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            await productSearchService.IndexProductAsync(notification.Product.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to index newly created ProductRoot {ProductRootId}", notification.Product.Id);
        }
    }

    public async Task HandleAsync(ProductSavedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            await productSearchService.IndexProductAsync(notification.Product.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to re-index saved ProductRoot {ProductRootId}", notification.Product.Id);
        }
    }

    public async Task HandleAsync(ProductDeletedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            await productSearchService.RemoveProductAsync(notification.ProductId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove deleted ProductRoot {ProductRootId} from search index", notification.ProductId);
        }
    }

    public Task HandleAsync(StockReservedNotification notification, CancellationToken cancellationToken) =>
        ReindexForStockChangeAsync(notification.ProductId, cancellationToken);

    public Task HandleAsync(StockAllocatedNotification notification, CancellationToken cancellationToken) =>
        ReindexForStockChangeAsync(notification.ProductId, cancellationToken);

    public Task HandleAsync(StockReleasedNotification notification, CancellationToken cancellationToken) =>
        ReindexForStockChangeAsync(notification.ProductId, cancellationToken);

    public Task HandleAsync(StockAdjustedNotification notification, CancellationToken cancellationToken) =>
        ReindexForStockChangeAsync(notification.ProductId, cancellationToken);

    private async Task ReindexForStockChangeAsync(Guid productId, CancellationToken cancellationToken)
    {
        if (productId == Guid.Empty || efCoreScopeProvider == null)
        {
            return;
        }

        try
        {
            List<Guid> affectedRootIds;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                affectedRootIds = await scope.ExecuteWithContextAsync(async db =>
                {
                    var affectedProductIds = new HashSet<Guid> { productId };
                    var frontier = new List<Guid> { productId };

                    // Walk up any ExplodeComponents parent bundles (bounded depth) so bundle stock updates stay fresh
                    for (var depth = 0; depth < MaxAncestorBundleDepth && frontier.Count > 0; depth++)
                    {
                        var parentBundleIds = await db.ProductBundleComponents
                            .AsNoTracking()
                            .Where(c => !c.IsOptional &&
                                        c.Quantity > 0 &&
                                        frontier.Contains(c.ComponentProductId) &&
                                        c.BundleProduct != null &&
                                        c.BundleProduct.IsBundle &&
                                        c.BundleProduct.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                            .Select(c => c.BundleProductId)
                            .Distinct()
                            .ToListAsync(cancellationToken);

                        var nextFrontier = new List<Guid>();
                        foreach (var parentId in parentBundleIds)
                        {
                            if (affectedProductIds.Add(parentId))
                            {
                                nextFrontier.Add(parentId);
                            }
                        }

                        frontier = nextFrontier;
                    }

                    var productIdList = affectedProductIds.ToList();
                    return await db.Products
                        .AsNoTracking()
                        .Where(p => productIdList.Contains(p.Id))
                        .Select(p => p.ProductRootId)
                        .Distinct()
                        .ToListAsync(cancellationToken);
                });
                scope.Complete();
            }

            foreach (var rootId in affectedRootIds)
            {
                await productSearchService.IndexProductAsync(rootId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to re-index Product {ProductId} after inventory change", productId);
        }
    }
}
