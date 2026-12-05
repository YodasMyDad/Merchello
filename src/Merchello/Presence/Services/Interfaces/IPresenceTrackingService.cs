using Merchello.Presence.Models;

namespace Merchello.Presence.Services.Interfaces;

public interface IPresenceTrackingService
{
    /// <summary>
    /// Marks a SignalR connection as active when it connects.
    /// </summary>
    void RegisterConnection(string connectionId);

    /// <summary>
    /// Joins a connection to an entity presence group.
    /// Returns false if rejected (e.g. disconnected connection or per-connection entity cap reached).
    /// </summary>
    bool Join(string entityKey, EntityPresenceRecord record, bool requireActiveConnection = false);

    /// <summary>
    /// Removes a connection from an entity presence group.
    /// </summary>
    bool Leave(string entityKey, string connectionId);

    /// <summary>
    /// Marks the connection inactive and removes it from all entities.
    /// Returns the entity keys that were affected.
    /// </summary>
    IReadOnlyList<string> LeaveAll(string connectionId);

    void Heartbeat(string connectionId);

    IReadOnlyList<EntityPresenceRecord> GetPresence(string entityKey);

    /// <summary>
    /// Removes presence records older than <paramref name="maxAge"/>.
    /// Returns the removed (entityKey, connectionId) entries so callers can remove stale connections
    /// from SignalR groups and broadcast updated presence lists.
    /// </summary>
    IReadOnlyList<StalePresenceEntry> RemoveStale(TimeSpan maxAge);
}
