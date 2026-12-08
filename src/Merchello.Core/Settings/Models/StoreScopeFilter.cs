namespace Merchello.Core.Settings.Models;

/// <summary>
/// Captures store-scoping parameters suitable for EF Core LINQ expression translation
/// across both SQLite and SQL Server.
/// </summary>
public readonly record struct StoreScopeFilter(
    bool IsAllStores,
    bool IsDefaultStore,
    Guid StoreId)
{
    /// <summary>
    /// Optional explicit allow-list when <see cref="IsAllStores"/> is requested by a non-admin user
    /// who has access to a subset (2..N-1) of active stores. Null means unrestricted across all stores.
    /// </summary>
    public IReadOnlySet<Guid>? AllowedStoreIds { get; init; }

    /// <summary>
    /// True when <see cref="AllowedStoreIds"/> includes the default store (so legacy <c>StoreId == null</c> rows match).
    /// </summary>
    public bool AllowedIncludesDefault { get; init; }

    /// <summary>
    /// True when this scope represents an unrestricted all-stores view (admin or user with access to all stores).
    /// </summary>
    public bool IsUnrestrictedAllStores => IsAllStores && AllowedStoreIds == null;

    /// <summary>
    /// Evaluates whether an entity's nullable <paramref name="entityStoreId"/> belongs to this store scope.
    /// Legacy rows with <c>StoreId == null</c> match when <see cref="IsDefaultStore"/>, unrestricted <see cref="IsAllStores"/>,
    /// or restricted all-stores including the default store.
    /// </summary>
    public bool Matches(Guid? entityStoreId)
    {
        if (IsAllStores)
        {
            if (AllowedStoreIds == null)
            {
                return true;
            }

            return !entityStoreId.HasValue
                ? AllowedIncludesDefault
                : AllowedStoreIds.Contains(entityStoreId.Value);
        }

        return IsDefaultStore
            ? (!entityStoreId.HasValue || entityStoreId.Value == StoreId)
            : entityStoreId == StoreId;
    }

    /// <summary>
    /// Returns the <see cref="Guid"/> to stamp on newly created store-scoped entities
    /// (null when default store has not yet been persisted in the database).
    /// </summary>
    public Guid? StampStoreId => StoreId == Guid.Empty ? null : StoreId;
}
