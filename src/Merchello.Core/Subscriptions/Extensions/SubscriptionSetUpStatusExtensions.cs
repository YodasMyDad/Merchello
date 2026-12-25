using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Extensions;

public static class SubscriptionSetUpStatusExtensions
{
    public static string GetStatusLabel(this SubscriptionSetUpStatus status) => status switch
    {
        SubscriptionSetUpStatus.NotStarted => "Not set up",
        SubscriptionSetUpStatus.Failed => "Set-up failed",
        SubscriptionSetUpStatus.Unknown => "Outcome unknown",
        SubscriptionSetUpStatus.Waiting => "Waiting for you",
        SubscriptionSetUpStatus.Refunded => "Refunded",
        _ => status.ToString()
    };

    public static string GetStatusCssClass(this SubscriptionSetUpStatus status) => status switch
    {
        SubscriptionSetUpStatus.Failed => "danger",
        SubscriptionSetUpStatus.NotStarted or SubscriptionSetUpStatus.Unknown or SubscriptionSetUpStatus.Waiting => "warning",
        _ => "default"
    };
}
