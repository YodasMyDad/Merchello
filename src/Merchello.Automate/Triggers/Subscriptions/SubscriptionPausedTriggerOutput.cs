using Merchello.Automate.Triggers.Base;

namespace Merchello.Automate.Triggers.Subscriptions;

public sealed class SubscriptionPausedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid SubscriptionId { get; init; }
    public Guid CustomerId { get; init; }
    public string PlanName { get; init; } = string.Empty;
    public string PaymentProviderAlias { get; init; } = string.Empty;
    public DateTime? ResumeAtUtc { get; init; }
    public DateTime DateUpdatedUtc { get; init; }
}
