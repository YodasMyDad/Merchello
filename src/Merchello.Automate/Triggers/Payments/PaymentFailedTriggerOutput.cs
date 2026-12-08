using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Payments;

public sealed class PaymentFailedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid? InvoiceId { get; init; }
    public string? InvoiceNumber { get; init; }
    public string ProviderAlias { get; init; } = string.Empty;
    public string? TransactionId { get; init; }
    public bool IsCancelled { get; init; }
    public string? Reason { get; init; }
    public decimal? Amount { get; init; }
    public string? CurrencyCode { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
}
