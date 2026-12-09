namespace Merchello.Automate.Actions.Subscriptions;

public sealed class PauseSubscriptionActionOutput
{
    public Guid SubscriptionId { get; init; }
    public string Status { get; init; } = string.Empty;
    public bool IsPaused { get; init; }
}
