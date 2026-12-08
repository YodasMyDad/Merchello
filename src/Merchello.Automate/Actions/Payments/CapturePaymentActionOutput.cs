namespace Merchello.Automate.Actions.Payments;

public sealed class CapturePaymentActionOutput
{
    public Guid PaymentId { get; init; }
    public Guid InvoiceId { get; init; }
    public decimal Amount { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal? AmountInStoreCurrency { get; init; }
    public string? StoreCurrencyCode { get; init; }
    public string? TransactionId { get; init; }
    public bool PaymentSuccess { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
