namespace Merchello.Presence.Models;

/// <summary>
/// Identifies a stale connection that was removed from an entity presence group.
/// </summary>
public sealed record StalePresenceEntry(string EntityKey, string ConnectionId);
