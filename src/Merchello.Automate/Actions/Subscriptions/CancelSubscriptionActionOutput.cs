namespace Merchello.Automate.Actions.Subscriptions;

public sealed class CancelSubscriptionActionOutput
{
    public Guid SubscriptionId { get; init; }
    public string Status { get; init; } = string.Empty;
    public bool CancelAtPeriodEnd { get; init; }
}
