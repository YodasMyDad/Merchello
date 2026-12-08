using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Subscription;

public class SubscriptionPaymentFailedNotification(
    Subscriptions.Models.Subscription subscription,
    string? failureReason = null) : MerchelloNotification
{
    public Subscriptions.Models.Subscription Subscription { get; } = subscription;
    public string? FailureReason { get; } = failureReason;
}
