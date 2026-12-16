using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Products.Handlers;

/// <summary>
/// Automatically promotes <see cref="Accounting.Models.OrderStatus.AwaitingStock"/> orders
/// in FIFO order when tracked stock is replenished or existing reservations are released.
/// </summary>
[NotificationHandlerPriority(1500)]
public class BackorderPromotionHandler(
    IBackorderPromotionService backorderPromotionService,
    ILogger<BackorderPromotionHandler> logger)
    : INotificationAsyncHandler<StockAdjustedNotification>,
      INotificationAsyncHandler<StockReleasedNotification>
{
    public async Task HandleAsync(StockAdjustedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.NewStock <= notification.PreviousStock)
        {
            return;
        }

        try
        {
            await backorderPromotionService.PromoteAwaitingStockOrdersAsync(
                notification.ProductId,
                notification.WarehouseId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break stock adjustments
            logger.LogError(
                ex,
                "Error promoting awaiting-stock orders after stock adjustment for product {ProductId} at warehouse {WarehouseId}.",
                notification.ProductId,
                notification.WarehouseId);
        }
    }

    public async Task HandleAsync(StockReleasedNotification notification, CancellationToken cancellationToken)
    {
        if (notification.Quantity <= 0)
        {
            return;
        }

        try
        {
            await backorderPromotionService.PromoteAwaitingStockOrdersAsync(
                notification.ProductId,
                notification.WarehouseId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            // Side-effect handler: never rethrow and break stock releases
            logger.LogError(
                ex,
                "Error promoting awaiting-stock orders after reservation release for product {ProductId} at warehouse {WarehouseId}.",
                notification.ProductId,
                notification.WarehouseId);
        }
    }
}
