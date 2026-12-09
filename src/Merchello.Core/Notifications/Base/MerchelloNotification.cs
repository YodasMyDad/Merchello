using Umbraco.Cms.Core.Notifications;

namespace Merchello.Core.Notifications.Base;

/// <summary>
/// Base class for all Merchello notifications.
/// Provides a per-notification <see cref="State"/> dictionary for sharing data between handlers
/// executing at different priorities on the same notification instance (and back to the publisher caller).
/// </summary>
public abstract class MerchelloNotification : INotification
{
    /// <summary>
    /// Gets a dictionary for sharing state between handlers of the same notification instance
    /// (for example, an enrichment handler at priority 2050 passing data to an email handler at priority 2100).
    /// State is scoped to this notification instance and is not copied between separate Before and After notifications.
    /// </summary>
    /// <example>
    /// // In an enrichment handler (priority 2050):
    /// notification.State["erpRegion"] = "EU";
    ///
    /// // In a downstream handler on the same notification (priority 2150):
    /// var region = notification.State.TryGetValue("erpRegion", out var value) ? value as string : null;
    /// </example>
    public IDictionary<string, object?> State { get; } = new Dictionary<string, object?>();
}
