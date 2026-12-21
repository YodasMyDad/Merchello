using Merchello.Automate.Triggers.Base;

namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionPaymentFailedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid SubscriptionId { get; init; }
    public Guid CustomerId { get; init; }
    public string PlanName { get; init; } = string.Empty;
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string? FailureReason { get; init; }
    public DateTime DateUpdatedUtc { get; init; }
}
