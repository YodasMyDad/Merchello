using Umbraco.Cms.Core.Notifications;

namespace Merchello.Automate.Bridge.Notifications;

/// <summary>
/// Base class for immutable, pre-enriched bridge notifications published to Umbraco's
/// <see cref="Umbraco.Cms.Core.Events.IEventAggregator"/> for consumption by Merchello Automate triggers.
/// Carries Umbraco Automate origin metadata so native cycle detection (<c>SkipOnCycle</c> / <c>SkipAlways</c>)
/// works transparently across the Merchello notification bridge.
/// </summary>
public abstract class MerchelloAutomateBridgeNotificationBase : INotification
{
    public DateTime OccurredAtUtc { get; init; } = DateTime.UtcNow;

    public Guid? OriginRunId { get; init; }

    public IReadOnlyList<Guid>? OriginAutomationChain { get; init; }
}
