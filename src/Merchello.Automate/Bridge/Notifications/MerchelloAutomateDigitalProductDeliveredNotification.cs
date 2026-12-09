namespace Merchello.Automate.Bridge.Notifications;

/// <summary>
/// Safe digital product delivery bridge notification.
/// Excludes signed HMAC download tokens/URLs so secret download links are not persisted in run logs.
/// </summary>
public sealed class MerchelloAutomateDigitalProductDeliveredNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid InvoiceId { get; init; }
    public required string InvoiceNumber { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public int LinkCount { get; init; }
    public IReadOnlyList<string> FileNames { get; init; } = [];
    public DateTime? EarliestExpiryUtc { get; init; }
    public DateTime DeliveredAtUtc { get; init; }
}
