using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Settings.Services.Interfaces;

/// <summary>
/// Companion Multi-Store management and resolution service (P3).
/// Leaves <see cref="IMerchelloStoreSettingsService"/> 100% binary and source compatible.
/// </summary>
public interface IMerchelloMultiStoreService
{
    /// <summary>
    /// Returns all stores ordered by IsDefault desc, SortOrder asc, DisplayName asc.
    /// </summary>
    Task<List<MerchelloStore>> GetAllStoresAsync(bool includeInactive = false, CancellationToken ct = default);

    /// <summary>
    /// Returns a store by ID with its domain bindings.
    /// </summary>
    Task<MerchelloStore?> GetStoreByIdAsync(Guid storeId, CancellationToken ct = default);

    /// <summary>
    /// Returns a store by normalized StoreKey with its domain bindings.
    /// </summary>
    Task<MerchelloStore?> GetStoreByKeyAsync(string storeKey, CancellationToken ct = default);

    /// <summary>
    /// Returns the default store (ensuring a default row is returned or synthesized cleanly).
    /// </summary>
    Task<MerchelloStore?> GetDefaultStoreAsync(CancellationToken ct = default);

    /// <summary>
    /// Resolves the active store for a request using priority:
    /// 1) Explicit header/query (ID or StoreKey), 2) Umbraco root node key / Store Picker value,
    /// 3) Hostname + optional PathPrefix binding, 4) Default store.
    /// </summary>
    Task<(MerchelloStore? Store, bool IsMultiStoreActive)> ResolveStoreAsync(
        string? explicitStoreToken,
        Guid? umbracoRootKey,
        string? host,
        string? path,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the number of active stores (cached).
    /// </summary>
    Task<int> GetActiveStoreCountAsync(CancellationToken ct = default);

    /// <summary>
    /// Creates a new store, optionally cloning non-transactional, non-secret settings/templates from an existing store.
    /// </summary>
    Task<CrudResult<MerchelloStore>> CreateStoreAsync(CreateStoreParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Updates store metadata (display name, active flag, default flag, sort order, mode, allowed User Group keys).
    /// </summary>
    Task<CrudResult<MerchelloStore>> UpdateStoreMetadataAsync(UpdateStoreMetadataParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Archives (deactivates) a non-default store.
    /// </summary>
    Task<CrudResult<bool>> ArchiveStoreAsync(Guid storeId, CancellationToken ct = default);

    /// <summary>
    /// Counts what a store still has to finish, so that staff know it before they archive the store.
    /// </summary>
    Task<StoreOpenBusinessDto> GetOpenBusinessAsync(Guid storeId, CancellationToken ct = default) =>
        Task.FromResult(new StoreOpenBusinessDto());

    /// <summary>
    /// Replaces all domain and Umbraco site root bindings for a store. Use <see cref="ChangeStoreDomainsAsync"/> when the
    /// list may be old.
    /// </summary>
    Task<CrudResult<List<MerchelloStoreDomain>>> SetStoreDomainsAsync(
        Guid storeId,
        List<StoreDomainInput> domains,
        CancellationToken ct = default);

    /// <summary>
    /// Returns assigned ProductRoot IDs for a store.
    /// </summary>
    Task<List<Guid>> GetStoreProductIdsAsync(Guid storeId, CancellationToken ct = default);

    /// <summary>
    /// Updates store catalog restriction mode and replaces all assigned ProductRoot IDs. Use
    /// <see cref="ChangeStoreProductsAsync"/> when the list may be old.
    /// </summary>
    Task<CrudResult<bool>> SetStoreProductsAsync(
        Guid storeId,
        bool restrictCatalogToAssignedProducts,
        List<Guid> productRootIds,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the store IDs that explicitly include a ProductRoot.
    /// </summary>
    Task<List<Guid>> GetProductStoreIdsAsync(Guid productRootId, CancellationToken ct = default);

    /// <summary>
    /// Replaces the stores that include a ProductRoot. Use <see cref="ChangeProductStoresAsync"/> when the list may be old.
    /// </summary>
    Task<CrudResult<bool>> SetProductStoreAssignmentsAsync(
        Guid productRootId,
        List<Guid> storeIds,
        CancellationToken ct = default);

    /// <summary>
    /// Returns assigned Warehouse IDs for a store.
    /// </summary>
    Task<List<Guid>> GetStoreWarehouseIdsAsync(Guid storeId, CancellationToken ct = default);

    /// <summary>
    /// Updates store warehouse restriction mode and replaces all assigned Warehouse IDs. Use
    /// <see cref="ChangeStoreWarehousesAsync"/> when the list may be old.
    /// </summary>
    Task<CrudResult<bool>> SetStoreWarehousesAsync(
        Guid storeId,
        bool restrictWarehousesToAssigned,
        List<Guid> warehouseIds,
        CancellationToken ct = default);

    /// <summary>
    /// Returns provider override status (Global vs Store Override) for all configured providers in a store.
    /// </summary>
    Task<List<StoreProviderOverrideSummaryDto>> GetStoreProviderOverridesAsync(
        Guid storeId,
        CancellationToken ct = default);

    /// <summary>
    /// Reverts a store-specific provider override back to inheriting the Global configuration.
    /// </summary>
    Task<CrudResult<bool>> RevertProviderOverrideAsync(
        Guid storeId,
        string providerType,
        string providerKey,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the ProductRoot IDs allowed for the current store, or null if the store inherits the full catalog.
    /// </summary>
    Task<HashSet<Guid>?> GetAllowedProductRootIdsAsync(Guid storeId, CancellationToken ct = default);

    /// <summary>
    /// Returns the Warehouse IDs allowed for the current store, or null if the store inherits all warehouses.
    /// </summary>
    Task<HashSet<Guid>?> GetAllowedWarehouseIdsAsync(Guid storeId, CancellationToken ct = default);

    /// <summary>
    /// Ensures the default store row exists in persistence (and repairs legacy rows missing <c>IsDefault = true</c>)
    /// so single-store installs always appear in store management and cloning selectors.
    /// </summary>
    Task EnsureDefaultStoreExistsAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Atomically assigns a single <c>ProductRoot</c> to a catalog-restricted store without
    /// replacing existing store product assignments (idempotent under concurrent product creation).
    /// </summary>
    Task<CrudResult<bool>> AssignProductToStoreAsync(
        Guid storeId,
        Guid productRootId,
        CancellationToken ct = default) =>
        Task.FromResult(new CrudResult<bool> { ResultObject = true });

    /// <summary>
    /// Returns display summaries for all <c>ProductRoot</c> records assigned to the specified store.
    /// </summary>
    Task<List<StoreAssignedProductSummaryDto>> GetStoreAssignedProductsAsync(
        Guid storeId,
        CancellationToken ct = default) =>
        Task.FromResult<List<StoreAssignedProductSummaryDto>>([]);

    /// <summary>
    /// Changes single store details and leaves the others alone. A field that no longer has its expected value is
    /// refused with a <see cref="StoreSettingConflictMessage"/>, and a field that needs an administrator with an
    /// <see cref="AdministratorRequiredMessage"/>.
    /// </summary>
    Task<CrudResult<MerchelloStore>> ChangeStoreMetadataAsync(
        ChangeStoreMetadataParameters parameters,
        CancellationToken ct = default) =>
        StoreChangesFallback.ChangeStoreMetadataAsync(this, parameters, ct);

    /// <summary>
    /// Adds, edits and removes single domain bindings and leaves the others alone. Returns all bindings of the store. A
    /// binding that somebody else changed is refused with a <see cref="StoreSettingConflictMessage"/> that holds the
    /// current bindings.
    /// </summary>
    Task<CrudResult<List<MerchelloStoreDomain>>> ChangeStoreDomainsAsync(
        ChangeStoreDomainsParameters parameters,
        CancellationToken ct = default) =>
        StoreChangesFallback.ChangeStoreDomainsAsync(this, parameters, ct);

    /// <summary>
    /// Adds products to and removes products from a store, and leaves all its other products alone.
    /// </summary>
    Task<CrudResult<bool>> ChangeStoreProductsAsync(
        ChangeStoreProductsParameters parameters,
        CancellationToken ct = default) =>
        StoreChangesFallback.ChangeStoreProductsAsync(this, parameters, ct);

    /// <summary>
    /// Adds warehouses to and removes warehouses from a store, and leaves all its other warehouses alone.
    /// </summary>
    Task<CrudResult<bool>> ChangeStoreWarehousesAsync(
        ChangeStoreWarehousesParameters parameters,
        CancellationToken ct = default) =>
        StoreChangesFallback.ChangeStoreWarehousesAsync(this, parameters, ct);

    /// <summary>
    /// Adds a product to stores and removes it from stores, and leaves its other stores alone.
    /// </summary>
    Task<CrudResult<bool>> ChangeProductStoresAsync(
        ChangeProductStoresParameters parameters,
        CancellationToken ct = default) =>
        StoreChangesFallback.ChangeProductStoresAsync(this, parameters, ct);
}
