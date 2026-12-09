using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutRecoveryConvertedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid AbandonedCheckoutId { get; init; }
    public Guid InvoiceId { get; init; }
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
