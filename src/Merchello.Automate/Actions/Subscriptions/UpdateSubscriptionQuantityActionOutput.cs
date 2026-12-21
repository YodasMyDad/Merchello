namespace Merchello.Automate.Actions.Subscriptions;

public sealed class UpdateSubscriptionQuantityActionOutput
{
    public Guid SubscriptionId { get; init; }
    public int Quantity { get; init; }
    public string Status { get; init; } = string.Empty;
}
