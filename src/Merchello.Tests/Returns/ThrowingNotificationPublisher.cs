using Merchello.Core.Notifications.Interfaces;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Tests.Returns;

/// <summary>
/// Fails when one kind of notification is published after the change was saved.
/// </summary>
internal sealed class ThrowingNotificationPublisher(IMerchelloNotificationPublisher inner, Type notificationType) : IMerchelloNotificationPublisher
{
    public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification =>
        notification.GetType() == notificationType
            ? throw new InvalidOperationException("The listener failed.")
            : inner.PublishAsync(notification, cancellationToken);

    public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : ICancelableNotification =>
        inner.PublishCancelableAsync(notification, cancellationToken);
}
