using Merchello.Automate.Triggers.Base;

namespace Merchello.Automate.Triggers.Returns;

public sealed class ReturnRefundedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid ReturnId { get; init; }
    public string RmaNumber { get; init; } = string.Empty;
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public string ReturnType { get; init; } = string.Empty;
    public decimal RefundAmount { get; init; }
    public decimal RestockingFee { get; init; }
    public string CurrencyCode { get; init; } = "USD";
    public decimal? RefundAmountInStoreCurrency { get; init; }
    public Guid? RefundPaymentId { get; init; }
    public Guid? GiftCardId { get; init; }
    public Guid? ExchangeInvoiceId { get; init; }
    public DateTime DateCompletedUtc { get; init; }
}
