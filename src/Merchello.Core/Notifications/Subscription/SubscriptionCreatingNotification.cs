using Merchello.Core.Notifications.Base;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionCreatingNotification(Subscriptions.Models.Subscription subscription)
    : MerchelloCancelableNotification<Subscriptions.Models.Subscription>(subscription)
{
    public Subscriptions.Models.Subscription Subscription => Entity;
}
