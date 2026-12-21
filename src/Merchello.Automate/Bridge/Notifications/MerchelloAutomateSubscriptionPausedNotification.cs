namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateSubscriptionPausedNotification : MerchelloAutomateBridgeNotificationBase
{
    public Guid SubscriptionId { get; init; }
    public Guid CustomerId { get; init; }
    public string PlanName { get; init; } = string.Empty;
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public DateTime? ResumeAtUtc { get; init; }
    public DateTime DateUpdatedUtc { get; init; }
}
