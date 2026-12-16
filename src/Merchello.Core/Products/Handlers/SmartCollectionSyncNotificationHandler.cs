using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Handlers;

/// <summary>
/// Incrementally refreshes automated (Smart) collection memberships when products are created/saved
/// (including status/price/tag/vendor changes) or when variant stock changes.
/// Runs at priority 1600 so updated collections are materialized before Search indexing (2150) and Webhooks (2200).
/// </summary>
[NotificationHandlerPriority(1600)]
public class SmartCollectionSyncNotificationHandler(
    ISmartCollectionService smartCollectionService,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<SmartCollectionSyncNotificationHandler> logger,
    ISeedDataInstallationState? seedDataInstallationState = null) :
    INotificationAsyncHandler<ProductCreatedNotification>,
    INotificationAsyncHandler<ProductSavedNotification>,
    INotificationAsyncHandler<StockAdjustedNotification>,
    INotificationAsyncHandler<StockReservedNotification>,
    INotificationAsyncHandler<StockAllocatedNotification>,
    INotificationAsyncHandler<StockReleasedNotification>
{
    private const int MaxAncestorBundleDepth = 16;

    public async Task HandleAsync(ProductCreatedNotification notification, CancellationToken cancellationToken)
    {
        if (seedDataInstallationState?.IsInstalling == true)
        {
            return;
        }

        try
        {
            await smartCollectionService.RefreshAutomatedCollectionsForProductAsync(
                notification.Product.Id,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to refresh automated collections after ProductCreatedNotification for {ProductRootId}.",
                notification.Product.Id);
        }
    }

    public async Task HandleAsync(ProductSavedNotification notification, CancellationToken cancellationToken)
    {
        if (seedDataInstallationState?.IsInstalling == true)
        {
            return;
        }

        try
        {
            await smartCollectionService.RefreshAutomatedCollectionsForProductAsync(
                notification.Product.Id,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to refresh automated collections after ProductSavedNotification for {ProductRootId}.",
                notification.Product.Id);
        }
    }

    public Task HandleAsync(StockAdjustedNotification notification, CancellationToken cancellationToken) =>
        RefreshForStockChangeAsync(notification.ProductId, cancellationToken);

    public Task HandleAsync(StockReservedNotification notification, CancellationToken cancellationToken) =>
        RefreshForStockChangeAsync(notification.ProductId, cancellationToken);

    public Task HandleAsync(StockAllocatedNotification notification, CancellationToken cancellationToken) =>
        RefreshForStockChangeAsync(notification.ProductId, cancellationToken);

    public Task HandleAsync(StockReleasedNotification notification, CancellationToken cancellationToken) =>
        RefreshForStockChangeAsync(notification.ProductId, cancellationToken);

    private async Task RefreshForStockChangeAsync(Guid productId, CancellationToken cancellationToken)
    {
        if (productId == Guid.Empty || seedDataInstallationState?.IsInstalling == true)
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
                    var hasAutomated = await db.ProductCollections
                        .AsNoTracking()
                        .AnyAsync(c => c.CollectionType == CollectionType.Automated, cancellationToken);
                    if (!hasAutomated)
                    {
                        return [];
                    }

                    var affectedProductIds = new HashSet<Guid> { productId };
                    var frontier = new List<Guid> { productId };

                    // Walk up any ExplodeComponents parent bundles so bundle InStock smart rules stay synchronized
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

            if (affectedRootIds.Count > 0)
            {
                await smartCollectionService.RefreshAutomatedCollectionsForProductsAsync(
                    affectedRootIds,
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to refresh automated collections after stock change for product {ProductId}.",
                productId);
        }
    }
}
