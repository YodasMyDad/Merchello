using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionEndedNotification(Subscriptions.Models.Subscription subscription) : MerchelloNotification
{
    public Subscriptions.Models.Subscription Subscription { get; } = subscription;
}
