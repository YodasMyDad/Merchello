namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateCheckoutRecoveryConvertedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid AbandonedCheckoutId { get; init; }
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public string? CustomerEmail { get; init; }
    public decimal OrderTotal { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public DateTime OriginalAbandonmentDateUtc { get; init; }
    public DateTime RecoveredDateUtc { get; init; }
    public DateTime ConvertedDateUtc { get; init; }
    public double HoursToConversion { get; init; }
}
