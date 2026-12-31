using Merchello.Core.Data;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Subscriptions.Services;

/// <summary>
/// Publishes notifications about subscriptions. A failure is logged and never reaches the caller.
/// </summary>
internal sealed class SubscriptionNotifier(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger logger)
{
    public async Task PublishAsync<TNotification>(TNotification notification, string notificationName)
        where TNotification : MerchelloNotification
    {
        try
        {
            await notificationPublisher.PublishAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error publishing {NotificationName}.", notificationName);
        }
    }

    /// <summary>Publishes a notification with the person the subscription is for, see <see cref="SubscriptionBuyer"/>.</summary>
    public async Task PublishAsync<TNotification>(Subscription subscription, Func<Subscription, TNotification> create)
        where TNotification : MerchelloNotification
    {
        Subscription forNotification;
        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            forNotification = await scope.ExecuteWithContextAsync(db =>
                SubscriptionBuyer.ForNotificationAsync(db, subscription, CancellationToken.None));
            scope.Complete();
        }
        catch (Exception ex)
        {
            // The email could go to somebody else's address
            logger.LogError(
                ex,
                "{NotificationName} of subscription {SubscriptionId} was not published: the order that started it could not be read.",
                typeof(TNotification).Name,
                subscription.Id);
            return;
        }

        await PublishAsync(create(forNotification), typeof(TNotification).Name);
    }
}
