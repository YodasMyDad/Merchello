namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionCreatedTriggerOutput
{
    public Guid? StoreId { get; init; }
    public string? StoreKey { get; init; }
    public Guid SubscriptionId { get; init; }
    public Guid CustomerId { get; init; }
    public Guid ProductId { get; init; }
    public string PlanName { get; init; } = string.Empty;
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string BillingInterval { get; init; } = string.Empty;
    public int BillingIntervalCount { get; init; }
    public decimal Amount { get; init; }
    public string CurrencyCode { get; init; } = "USD";
    public int Quantity { get; init; } = 1;
    public DateTime? NextBillingDateUtc { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
