namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomatePaymentDisputeOpenedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public required Guid PaymentId { get; init; }
    public required string DisputeId { get; init; }
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public string? Reason { get; init; }
    public decimal Amount { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal AmountInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
}
