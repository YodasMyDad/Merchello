using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Tests.Payments.Services;

/// <summary>Runs something just before a refund is sent.</summary>
internal sealed class BeforeRefundPublisher(IMerchelloNotificationPublisher inner, Func<Task> beforeRefund) : IMerchelloNotificationPublisher
{
    public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : INotification => inner.PublishAsync(notification, cancellationToken);

    public async Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
        where TNotification : ICancelableNotification
    {
        if (notification is PaymentRefundingNotification)
        {
            await beforeRefund();
        }

        return await inner.PublishCancelableAsync(notification, cancellationToken);
    }
}
