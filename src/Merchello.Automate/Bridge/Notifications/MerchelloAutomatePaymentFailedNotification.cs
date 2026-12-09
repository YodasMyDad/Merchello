namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomatePaymentFailedNotification : MerchelloAutomateBridgeNotificationBase
{
    public Guid? InvoiceId { get; init; }
    public string? InvoiceNumber { get; init; }
    public required string ProviderAlias { get; init; }
    public string? TransactionId { get; init; }
    public bool IsCancelled { get; init; }
    public string? Reason { get; init; }
    public decimal? Amount { get; init; }
    public string? CurrencyCode { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
}
