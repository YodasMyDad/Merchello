namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateInvoiceCancelledNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public int CancelledOrderCount { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
}
