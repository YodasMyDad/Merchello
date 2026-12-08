namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateCheckoutRecoveredNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid AbandonedCheckoutId { get; init; }
    public Guid? BasketId { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal BasketTotal { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public DateTime OriginalAbandonmentDateUtc { get; init; }
    public DateTime RecoveredDateUtc { get; init; }
    public double HoursToRecovery { get; init; }
}
