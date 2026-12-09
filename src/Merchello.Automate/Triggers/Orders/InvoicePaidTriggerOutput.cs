using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Orders;

public sealed class InvoicePaidTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid PaymentId { get; init; }
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public Guid? MemberKey { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public decimal AmountPaid { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public bool IsDigitalOnly { get; init; }
    public DateTime PaidAtUtc { get; init; }
}
