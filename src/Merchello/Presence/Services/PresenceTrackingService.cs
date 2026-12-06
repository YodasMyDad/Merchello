using Merchello.Presence.Models;
using Merchello.Presence.Services.Interfaces;

namespace Merchello.Presence.Services;

public sealed class PresenceTrackingService : IPresenceTrackingService
{
    public const int MaxEntitiesPerConnection = 20;

    // Single lock coordinates _entities, _connectionEntities, and _activeConnections so Join, Leave,
    // LeaveAll, Heartbeat, and RemoveStale can never interleave into zombie or orphaned states.
    private readonly object _lock = new();

    // entityKey → (connectionId → record)
    private readonly Dictionary<string, Dictionary<string, EntityPresenceRecord>> _entities = new(StringComparer.Ordinal);

    // connectionId → set of entity keys (reverse index for O(1) LeaveAll)
    private readonly Dictionary<string, HashSet<string>> _connectionEntities = new(StringComparer.Ordinal);

    // Currently connected SignalR connection IDs (prevents Join completing after OnDisconnectedAsync)
    private readonly HashSet<string> _activeConnections = new(StringComparer.Ordinal);

    public void RegisterConnection(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
        {
            return;
        }

        lock (_lock)
        {
            _activeConnections.Add(connectionId);
        }
    }

    public bool Join(string entityKey, EntityPresenceRecord record, bool requireActiveConnection = false)
    {
        if (string.IsNullOrWhiteSpace(entityKey) || string.IsNullOrEmpty(record.ConnectionId))
        {
            return false;
        }

        lock (_lock)
        {
            if (requireActiveConnection && !_activeConnections.Contains(record.ConnectionId))
            {
                return false;
            }

            if (!_connectionEntities.TryGetValue(record.ConnectionId, out var entityKeys))
            {
                entityKeys = new HashSet<string>(StringComparer.Ordinal);
                _connectionEntities[record.ConnectionId] = entityKeys;
            }

            // Cap concurrent entities per connection to prevent memory and SignalR group exhaustion
            if (!entityKeys.Contains(entityKey) && entityKeys.Count >= MaxEntitiesPerConnection)
            {
                return false;
            }

            if (!_entities.TryGetValue(entityKey, out var connections))
            {
                connections = new Dictionary<string, EntityPresenceRecord>(StringComparer.Ordinal);
                _entities[entityKey] = connections;
            }

            connections[record.ConnectionId] = record;
            entityKeys.Add(entityKey);
            return true;
        }
    }

    public bool Leave(string entityKey, string connectionId)
    {
        if (string.IsNullOrWhiteSpace(entityKey) || string.IsNullOrEmpty(connectionId))
        {
            return false;
        }

        lock (_lock)
        {
            var removed = false;
            if (_entities.TryGetValue(entityKey, out var connections))
            {
                removed = connections.Remove(connectionId);
                if (connections.Count == 0)
                {
                    _entities.Remove(entityKey);
                }
            }

            if (_connectionEntities.TryGetValue(connectionId, out var entityKeys))
            {
                entityKeys.Remove(entityKey);
                if (entityKeys.Count == 0)
                {
                    _connectionEntities.Remove(connectionId);
                }
            }

            return removed;
        }
    }

    public IReadOnlyList<string> LeaveAll(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
        {
            return [];
        }

        lock (_lock)
        {
            _activeConnections.Remove(connectionId);

            if (!_connectionEntities.Remove(connectionId, out var entityKeys) || entityKeys.Count == 0)
            {
                return [];
            }

            foreach (var entityKey in entityKeys)
            {
                if (_entities.TryGetValue(entityKey, out var connections))
                {
                    connections.Remove(connectionId);
                    if (connections.Count == 0)
                    {
                        _entities.Remove(entityKey);
                    }
                }
            }

            return [.. entityKeys];
        }
    }

    public void Heartbeat(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (!_connectionEntities.TryGetValue(connectionId, out var entityKeys))
            {
                return;
            }

            foreach (var entityKey in entityKeys)
            {
                if (_entities.TryGetValue(entityKey, out var connections) &&
                    connections.TryGetValue(connectionId, out var existing))
                {
                    connections[connectionId] = existing with { LastSeen = now };
                }
            }
        }
    }

    public IReadOnlyList<EntityPresenceRecord> GetPresence(string entityKey)
    {
        if (string.IsNullOrWhiteSpace(entityKey))
        {
            return [];
        }

        lock (_lock)
        {
            if (_entities.TryGetValue(entityKey, out var connections) && connections.Count > 0)
            {
                return [.. connections.Values];
            }

            return [];
        }
    }

    public IReadOnlyList<StalePresenceEntry> RemoveStale(TimeSpan maxAge)
    {
        var cutoff = DateTimeOffset.UtcNow - maxAge;
        List<StalePresenceEntry> removedEntries = [];

        lock (_lock)
        {
            List<string>? emptyEntityKeys = null;

            foreach (var (entityKey, connections) in _entities)
            {
                if (connections.Count == 0)
                {
                    emptyEntityKeys ??= [];
                    emptyEntityKeys.Add(entityKey);
                    continue;
                }

                List<string>? staleConnectionIds = null;
                foreach (var (connectionId, record) in connections)
                {
                    if (record.LastSeen < cutoff)
                    {
                        staleConnectionIds ??= [];
                        staleConnectionIds.Add(connectionId);
                    }
                }

                if (staleConnectionIds == null)
                {
                    continue;
                }

                foreach (var connectionId in staleConnectionIds)
                {
                    connections.Remove(connectionId);
                    removedEntries.Add(new StalePresenceEntry(entityKey, connectionId));

                    if (_connectionEntities.TryGetValue(connectionId, out var entityKeys))
                    {
                        entityKeys.Remove(entityKey);
                        if (entityKeys.Count == 0)
                        {
                            _connectionEntities.Remove(connectionId);
                        }
                    }
                }

                if (connections.Count == 0)
                {
                    emptyEntityKeys ??= [];
                    emptyEntityKeys.Add(entityKey);
                }
            }

            if (emptyEntityKeys != null)
            {
                foreach (var entityKey in emptyEntityKeys)
                {
                    _entities.Remove(entityKey);
                }
            }
        }

        return removedEntries;
    }
}
