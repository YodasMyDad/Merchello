namespace Merchello.Automate.Actions.Payments;

public sealed class ProcessRefundActionOutput
{
    public Guid RefundPaymentId { get; init; }
    public Guid OriginalPaymentId { get; init; }
    public Guid InvoiceId { get; init; }
    public decimal RefundAmount { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal? RefundAmountInStoreCurrency { get; init; }
    public string? StoreCurrencyCode { get; init; }
    public string Reason { get; init; } = string.Empty;
    public string? TransactionId { get; init; }
    public bool IsManualRefund { get; init; }
    public DateTime RefundedAtUtc { get; init; }
}
