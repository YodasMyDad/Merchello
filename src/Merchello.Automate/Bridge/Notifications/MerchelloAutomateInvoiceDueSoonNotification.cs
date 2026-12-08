namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateInvoiceDueSoonNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid InvoiceId { get; init; }
    public required string InvoiceNumber { get; init; }
    public int DaysUntilDue { get; init; }
    public DateTime? DueDateUtc { get; init; }
    public decimal BalanceDue { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal BalanceDueInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
}
