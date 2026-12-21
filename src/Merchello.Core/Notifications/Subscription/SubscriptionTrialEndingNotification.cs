using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionTrialEndingNotification(
    Subscriptions.Models.Subscription subscription,
    DateTime? trialEndsAtUtc = null) : MerchelloNotification
{
    public Subscriptions.Models.Subscription Subscription { get; } = subscription;
    public DateTime? TrialEndsAtUtc { get; } = trialEndsAtUtc ?? subscription.TrialEndsAt;
}
