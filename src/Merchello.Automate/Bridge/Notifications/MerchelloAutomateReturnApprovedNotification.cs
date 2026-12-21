namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateReturnApprovedNotification : MerchelloAutomateBridgeNotificationBase
{
    public Guid ReturnId { get; init; }
    public string RmaNumber { get; init; } = string.Empty;
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public string ReturnType { get; init; } = string.Empty;
    public string? ApprovedBy { get; init; }
    public string? Carrier { get; init; }
    public string? TrackingNumber { get; init; }
    public DateTime DateApprovedUtc { get; init; }
}
