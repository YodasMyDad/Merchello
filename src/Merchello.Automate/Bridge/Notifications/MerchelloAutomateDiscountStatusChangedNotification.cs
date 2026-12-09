namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateDiscountStatusChangedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid DiscountId { get; init; }
    public required string DiscountName { get; init; }
    public string? DiscountCode { get; init; }
    public required string OldStatus { get; init; }
    public required string NewStatus { get; init; }
    public DateTime StartsAtUtc { get; init; }
    public DateTime? EndsAtUtc { get; init; }
    public DateTime ChangedAtUtc { get; init; }
}
