using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionPausedNotification(
    Subscriptions.Models.Subscription subscription,
    DateTime? resumeAtUtc = null) : MerchelloNotification
{
    public Subscriptions.Models.Subscription Subscription { get; } = subscription;
    public DateTime? ResumeAtUtc { get; } = resumeAtUtc;
}
