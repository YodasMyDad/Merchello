using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Services.Interfaces;

/// <summary>
/// Ambient multi-store context for the current request, background job iteration, AI tool call, or automation action.
/// Defaults transparently to the single <c>"default"</c> store for zero-break compatibility on single-store installs.
/// </summary>
public interface IStoreContext
{
    /// <summary>
    /// Active store ID (<see cref="Guid.Empty"/> when running on an unpersisted default store bootstrap).
    /// </summary>
    Guid CurrentStoreId { get; }

    /// <summary>
    /// Normalized lowercase store key (defaults to <c>"default"</c>).
    /// </summary>
    string CurrentStoreKey { get; }

    /// <summary>
    /// True when the active store is the default store (legacy rows with <c>StoreId == null</c> belong to this store).
    /// </summary>
    bool IsDefaultStore { get; }

    /// <summary>
    /// True when two or more active stores exist in the database.
    /// </summary>
    bool IsMultiStoreActive { get; }

    /// <summary>
    /// True when an authorized Backoffice aggregate view (e.g., Orders / Overview) explicitly requested "All Stores".
    /// </summary>
    bool IsAllStoresScope { get; }

    /// <summary>
    /// Sets the store for the current ambient request scope.
    /// </summary>
    void SetStore(
        Guid storeId,
        string storeKey,
        bool isDefaultStore = true,
        bool isMultiStoreActive = false,
        bool isAllStoresScope = false);

    /// <summary>
    /// Pushes an explicit store scope for background jobs, webhooks, AI tools, or cross-store operations.
    /// Restores the previous store scope upon disposal.
    /// </summary>
    IDisposable BeginScope(Guid storeId, string? storeKey = null, bool isDefaultStore = false);

    /// <summary>
    /// Pushes an explicit store scope with an explicit multi-store active flag and restores the previous scope upon disposal.
    /// Default implementation delegates to <see cref="BeginScope(Guid, string?, bool)"/> for backwards compatibility.
    /// </summary>
    IDisposable BeginScope(Guid storeId, string? storeKey, bool isDefaultStore, bool isMultiStoreActive)
        => BeginScope(storeId, storeKey, isDefaultStore);

    /// <summary>
    /// Pushes an "All Stores" aggregate query scope and restores the previous scope upon disposal.
    /// </summary>
    IDisposable BeginAllStoresScope();

    /// <summary>
    /// Returns a value-type filter descriptor safe to capture in EF Core LINQ predicates.
    /// </summary>
    StoreScopeFilter GetScopeFilter();

    /// <summary>
    /// Returns the store ID to stamp on newly created entities (null when unpersisted default store).
    /// </summary>
    Guid? GetStampStoreId();

    /// <summary>
    /// Restricts an <see cref="IsAllStoresScope"/> view to a specific subset of accessible stores for non-admin users.
    /// </summary>
    void SetAllowedStores(IReadOnlyCollection<Guid>? allowedStoreIds, bool includesDefaultStore = false)
    {
    }
}
