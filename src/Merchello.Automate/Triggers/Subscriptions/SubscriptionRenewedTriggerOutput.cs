namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionRenewedTriggerOutput
{
    public Guid? StoreId { get; init; }
    public string? StoreKey { get; init; }
    public Guid SubscriptionId { get; init; }
    public Guid CustomerId { get; init; }
    public Guid? RenewalInvoiceId { get; init; }
    public string? RenewalInvoiceNumber { get; init; }
    public string PlanName { get; init; } = string.Empty;
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public string CurrencyCode { get; init; } = "USD";
    public DateTime? NextBillingDateUtc { get; init; }
    public DateTime DateUpdatedUtc { get; init; }
}
