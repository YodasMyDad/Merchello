using System.Runtime.CompilerServices;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Automate.Bridge;

/// <summary>
/// Gives each published Merchello notification one ID. Handling the same notification again returns the same
/// ID, while the next notification gets a new one even when all its values are equal.
/// </summary>
internal static class BridgedEventId
{
    private static readonly ConditionalWeakTable<INotification, object> EventIds = new();

    public static Guid For(INotification notification) =>
        (Guid)EventIds.GetValue(notification, static _ => Guid.NewGuid());
}
