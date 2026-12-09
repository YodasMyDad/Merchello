namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomatePaymentRefundedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public required Guid OriginalPaymentId { get; init; }
    public required Guid RefundPaymentId { get; init; }
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public decimal RefundAmount { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal RefundAmountInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public string? RefundReason { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
}
