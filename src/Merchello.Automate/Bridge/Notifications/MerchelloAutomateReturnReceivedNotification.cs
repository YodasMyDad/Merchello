namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateReturnReceivedNotification : MerchelloAutomateBridgeNotificationBase
{
    public Guid ReturnId { get; init; }
    public string RmaNumber { get; init; } = string.Empty;
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public string ReturnType { get; init; } = string.Empty;
    public int ReceivedQuantity { get; init; }
    public decimal RefundAmount { get; init; }
    public string CurrencyCode { get; init; } = "USD";
    public DateTime DateReceivedUtc { get; init; }
}
