using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Site.Shared.Services;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Tests.StarterSite;

/// <summary>Sends the product notifications to the starter site's handler, which the shared fixture does not know.</summary>
internal sealed class ProductNotificationForwarder(StarterProductTracker tracker) : IMerchelloNotificationPublisher
{
    public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification => notification switch
        {
            ProductCreatedNotification created => tracker.HandleAsync(created, cancellationToken),
            ProductSavedNotification saved => tracker.HandleAsync(saved, cancellationToken),
            _ => Task.CompletedTask
        };

    public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : ICancelableNotification => Task.FromResult(false);
}
