using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Tests.Settings;

/// <summary>
/// A store service of a project that was written before single changes existed: it has only the members of that time.
/// </summary>
internal sealed class OldMultiStoreService(IMerchelloMultiStoreService inner) : IMerchelloMultiStoreService
{
    public Task<List<MerchelloStore>> GetAllStoresAsync(bool includeInactive = false, CancellationToken ct = default) =>
        inner.GetAllStoresAsync(includeInactive, ct);

    public Task<MerchelloStore?> GetStoreByIdAsync(Guid storeId, CancellationToken ct = default) =>
        inner.GetStoreByIdAsync(storeId, ct);

    public Task<MerchelloStore?> GetStoreByKeyAsync(string storeKey, CancellationToken ct = default) =>
        inner.GetStoreByKeyAsync(storeKey, ct);

    public Task<MerchelloStore?> GetDefaultStoreAsync(CancellationToken ct = default) =>
        inner.GetDefaultStoreAsync(ct);

    public Task<(MerchelloStore? Store, bool IsMultiStoreActive)> ResolveStoreAsync(string? explicitStoreToken, Guid? umbracoRootKey, string? host, string? path, CancellationToken ct = default) =>
        inner.ResolveStoreAsync(explicitStoreToken, umbracoRootKey, host, path, ct);

    public Task<int> GetActiveStoreCountAsync(CancellationToken ct = default) =>
        inner.GetActiveStoreCountAsync(ct);

    public Task<CrudResult<MerchelloStore>> CreateStoreAsync(CreateStoreParameters parameters, CancellationToken ct = default) =>
        inner.CreateStoreAsync(parameters, ct);

    public Task<CrudResult<MerchelloStore>> UpdateStoreMetadataAsync(UpdateStoreMetadataParameters parameters, CancellationToken ct = default) =>
        inner.UpdateStoreMetadataAsync(parameters, ct);

    public Task<CrudResult<bool>> ArchiveStoreAsync(Guid storeId, CancellationToken ct = default) =>
        inner.ArchiveStoreAsync(storeId, ct);

    public Task<CrudResult<List<MerchelloStoreDomain>>> SetStoreDomainsAsync(Guid storeId, List<StoreDomainInput> domains, CancellationToken ct = default) =>
        inner.SetStoreDomainsAsync(storeId, domains, ct);

    public Task<List<Guid>> GetStoreProductIdsAsync(Guid storeId, CancellationToken ct = default) =>
        inner.GetStoreProductIdsAsync(storeId, ct);

    public Task<CrudResult<bool>> SetStoreProductsAsync(Guid storeId, bool restrictCatalogToAssignedProducts, List<Guid> productRootIds, CancellationToken ct = default) =>
        inner.SetStoreProductsAsync(storeId, restrictCatalogToAssignedProducts, productRootIds, ct);

    public Task<List<Guid>> GetProductStoreIdsAsync(Guid productRootId, CancellationToken ct = default) =>
        inner.GetProductStoreIdsAsync(productRootId, ct);

    public Task<CrudResult<bool>> SetProductStoreAssignmentsAsync(Guid productRootId, List<Guid> storeIds, CancellationToken ct = default) =>
        inner.SetProductStoreAssignmentsAsync(productRootId, storeIds, ct);

    public Task<List<Guid>> GetStoreWarehouseIdsAsync(Guid storeId, CancellationToken ct = default) =>
        inner.GetStoreWarehouseIdsAsync(storeId, ct);

    public Task<CrudResult<bool>> SetStoreWarehousesAsync(Guid storeId, bool restrictWarehousesToAssigned, List<Guid> warehouseIds, CancellationToken ct = default) =>
        inner.SetStoreWarehousesAsync(storeId, restrictWarehousesToAssigned, warehouseIds, ct);

    public Task<List<StoreProviderOverrideSummaryDto>> GetStoreProviderOverridesAsync(Guid storeId, CancellationToken ct = default) =>
        inner.GetStoreProviderOverridesAsync(storeId, ct);

    public Task<CrudResult<bool>> RevertProviderOverrideAsync(Guid storeId, string providerType, string providerKey, CancellationToken ct = default) =>
        inner.RevertProviderOverrideAsync(storeId, providerType, providerKey, ct);

    public Task<HashSet<Guid>?> GetAllowedProductRootIdsAsync(Guid storeId, CancellationToken ct = default) =>
        inner.GetAllowedProductRootIdsAsync(storeId, ct);

    public Task<HashSet<Guid>?> GetAllowedWarehouseIdsAsync(Guid storeId, CancellationToken ct = default) =>
        inner.GetAllowedWarehouseIdsAsync(storeId, ct);
}
