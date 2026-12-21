using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Inventory;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.BackInStock.Handlers;

/// <summary>
/// Signals <see cref="IBackInStockNotificationTrigger"/> whenever tracked stock increases, tracking is disabled,
/// or a stock reservation is released so waitlisted shoppers receive batched restock alerts promptly.
/// </summary>
[NotificationHandlerPriority(2200)]
public class BackInStockTriggerHandler(
    IBackInStockNotificationTrigger trigger,
    ILogger<BackInStockTriggerHandler> logger)
    : INotificationAsyncHandler<StockAdjustedNotification>,
      INotificationAsyncHandler<StockReleasedNotification>
{
    public Task HandleAsync(StockAdjustedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (notification.NewStock > notification.PreviousStock || notification.TrackStockDisabled)
            {
                trigger.SignalRestockDetected();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to signal BackInStockNotificationTrigger for product {ProductId}", notification.ProductId);
        }

        return Task.CompletedTask;
    }

    public Task HandleAsync(StockReleasedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (notification.Quantity > 0)
            {
                trigger.SignalRestockDetected();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to signal BackInStockNotificationTrigger on stock release for product {ProductId}", notification.ProductId);
        }

        return Task.CompletedTask;
    }
}
