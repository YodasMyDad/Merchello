using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Search.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Search.Handlers;

/// <summary>
/// Keeps the active <see cref="Providers.Interfaces.ISearchProvider"/> synchronized on product create/save/delete
/// notifications (P5.4). Catches and logs failures without ever rethrowing.
/// </summary>
[NotificationHandlerPriority(2150)]
public class SearchIndexNotificationHandler(
    IProductSearchService productSearchService,
    ILogger<SearchIndexNotificationHandler> logger) :
    INotificationAsyncHandler<ProductCreatedNotification>,
    INotificationAsyncHandler<ProductSavedNotification>,
    INotificationAsyncHandler<ProductDeletedNotification>
{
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
}
