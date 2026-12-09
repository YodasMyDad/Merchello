using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Payments;

public sealed class PaymentDisputeResolvedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid PaymentId { get; init; }
    public string? PaymentProviderAlias { get; init; }
    public string DisputeId { get; init; } = string.Empty;
    public string? Outcome { get; init; }
    public decimal Amount { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public DateTime ResolvedAtUtc { get; init; }
}
