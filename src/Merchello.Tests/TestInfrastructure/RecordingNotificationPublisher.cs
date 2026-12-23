using Merchello.Core.Notifications.Interfaces;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Passes every notification on to the real publisher and remembers it.
/// </summary>
public sealed class RecordingNotificationPublisher(IMerchelloNotificationPublisher inner) : IMerchelloNotificationPublisher
{
    public List<object> Published { get; } = [];

    public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification
    {
        Published.Add(notification);
        return inner.PublishAsync(notification, cancellationToken);
    }

    public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : ICancelableNotification =>
        inner.PublishCancelableAsync(notification, cancellationToken);
}
