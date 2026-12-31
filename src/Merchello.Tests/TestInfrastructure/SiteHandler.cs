using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Runs what a test has set in <see cref="SiteHandlers"/>, for every kind of notification.
/// </summary>
public sealed class SiteHandler<TNotification>(SiteHandlers handlers) : INotificationAsyncHandler<TNotification>
    where TNotification : INotification
{
    public Task HandleAsync(TNotification notification, CancellationToken cancellationToken) =>
        handlers.HandleAsync(notification, cancellationToken);
}
