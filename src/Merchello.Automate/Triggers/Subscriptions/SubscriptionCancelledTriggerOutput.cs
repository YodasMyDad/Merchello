namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionCancelledTriggerOutput
{
    public Guid? StoreId { get; init; }
    public string? StoreKey { get; init; }
    public Guid SubscriptionId { get; init; }
    public Guid CustomerId { get; init; }
    public string PlanName { get; init; } = string.Empty;
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public bool CancelAtPeriodEnd { get; init; }
    public string? Reason { get; init; }
    public DateTime DateUpdatedUtc { get; init; }
}
