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
    /// Evaluates whether an entity's nullable <paramref name="entityStoreId"/> belongs to this store scope.
    /// Legacy rows with <c>StoreId == null</c> match when <see cref="IsDefaultStore"/> or <see cref="IsAllStores"/>.
    /// </summary>
    public bool Matches(Guid? entityStoreId) =>
        IsAllStores || (IsDefaultStore
            ? (!entityStoreId.HasValue || entityStoreId.Value == StoreId)
            : entityStoreId == StoreId);

    /// <summary>
    /// Returns the <see cref="Guid"/> to stamp on newly created store-scoped entities
    /// (null when default store has not yet been persisted in the database).
    /// </summary>
    public Guid? StampStoreId => StoreId == Guid.Empty ? null : StoreId;
}
