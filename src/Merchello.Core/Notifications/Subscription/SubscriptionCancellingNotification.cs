using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionCancellingNotification(
    Subscriptions.Models.Subscription subscription,
    bool cancelAtPeriodEnd,
    string? reason) : MerchelloCancelableNotification<Subscriptions.Models.Subscription>(subscription)
{
    public Subscriptions.Models.Subscription Subscription => Entity;
    public bool CancelAtPeriodEnd { get; } = cancelAtPeriodEnd;
    public string? Reason { get; } = reason;
}
