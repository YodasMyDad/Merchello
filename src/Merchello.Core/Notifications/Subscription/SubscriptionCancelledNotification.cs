using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionCancelledNotification(
    Subscriptions.Models.Subscription subscription,
    bool cancelAtPeriodEnd,
    string? reason = null) : MerchelloNotification
{
    public Subscriptions.Models.Subscription Subscription { get; } = subscription;
    public bool CancelAtPeriodEnd { get; } = cancelAtPeriodEnd;
    public string? Reason { get; } = reason;
}
