using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Extensions;

public static class SubscriptionStatusExtensions
{
    public static string GetStatusLabel(this SubscriptionStatus status) => status switch
    {
        SubscriptionStatus.Trialing => "Trialing",
        SubscriptionStatus.Active => "Active",
        SubscriptionStatus.PastDue => "Past Due",
        SubscriptionStatus.Paused => "Paused",
        SubscriptionStatus.Cancelled => "Cancelled",
        SubscriptionStatus.Ended => "Ended",
        SubscriptionStatus.Unpaid => "Unpaid",
        _ => status.ToString()
    };

    public static string GetStatusCssClass(this SubscriptionStatus status) => status switch
    {
        SubscriptionStatus.Active => "positive",
        SubscriptionStatus.Trialing => "warning",
        SubscriptionStatus.Paused => "warning",
        SubscriptionStatus.PastDue => "danger",
        SubscriptionStatus.Cancelled => "danger",
        SubscriptionStatus.Unpaid => "danger",
        SubscriptionStatus.Ended => "default",
        _ => "default"
    };
}
