using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Payments;

public sealed class PaymentDisputeOpenedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid PaymentId { get; init; }
    public string DisputeId { get; init; } = string.Empty;
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public string? Reason { get; init; }
    public decimal Amount { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal AmountInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
}
