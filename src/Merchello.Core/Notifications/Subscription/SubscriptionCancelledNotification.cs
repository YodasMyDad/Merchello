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

    /// <summary>
    /// True when the payment provider did not cancel the subscription, and staff said that they stopped it there themselves.
    /// </summary>
    public bool IsOnlyInShop { get; init; }
}
