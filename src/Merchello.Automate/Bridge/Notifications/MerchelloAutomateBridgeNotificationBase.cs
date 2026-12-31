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
    /// <summary>
    /// Identifies the Merchello event behind this notification. It is the same when one event is handled again or
    /// published for several stores, and differs for the next event of the same kind.
    /// </summary>
    public Guid EventId { get; init; } = Guid.NewGuid();

    public DateTime OccurredAtUtc { get; init; } = DateTime.UtcNow;

    public Guid? OriginRunId { get; init; }

    public IReadOnlyList<Guid>? OriginAutomationChain { get; init; }

    /// <summary>
    /// Optional Merchello Store ID associated with the originating event (Multi-Store P3).
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Optional Merchello StoreKey associated with the originating event (Multi-Store P3).
    /// </summary>
    public string? StoreKey { get; set; }
}
