using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Single changes for settings and store services that were written before those existed: reads everything, applies the
/// changes, and saves everything. Unlike the built-in services, this cannot stop two saves at the same moment.
/// </summary>
internal static class StoreChangesFallback
{
    private const string StoreNotFound = "Store not found.";

    public static async Task<CrudResult<StoreConfigurationChangeResult>> ChangeStoreConfigurationAsync(
        IMerchelloStoreSettingsService service,
        ChangeStoreConfigurationParameters parameters,
        CancellationToken ct)
    {
        var result = new CrudResult<StoreConfigurationChangeResult>();
        if (parameters.Changes.Count == 0)
        {
            result.AddErrorMessage("At least one changed setting is required.");
            return result;
        }

        var current = await service.GetStoreConfigurationAsync(ct);
        if (!string.IsNullOrWhiteSpace(parameters.StoreKey) &&
            !string.Equals(parameters.StoreKey.Trim(), current.StoreKey, StringComparison.OrdinalIgnoreCase))
        {
            result.AddErrorMessage("Store configuration conflict: the settings belong to another store. Reload settings and try again.");
            return result;
        }

        var target = StoreConfigurationChanges.Apply(current, parameters.Changes, result);
        if (target == null)
        {
            return result;
        }

        if (!parameters.CanChangeAdministratorSettings && StoreConfigurationChanges.ChangesAdministratorSettings(current, target))
        {
            result.Messages.Add(StoreConfigurationChanges.CreateAdministratorRequiredMessage());
            return result;
        }

        var saved = await service.SaveStoreConfigurationAsync(target, ct);
        CopyMessages(saved, result);
        if (saved.Success)
        {
            result.ResultObject = new StoreConfigurationChangeResult { Previous = current, Current = saved.ResultObject ?? target };
        }

        return result;
    }

    public static async Task<CrudResult<MerchelloStore>> ChangeStoreMetadataAsync(
        IMerchelloMultiStoreService service,
        ChangeStoreMetadataParameters parameters,
        CancellationToken ct)
    {
        var result = new CrudResult<MerchelloStore>();
        if (await service.GetStoreByIdAsync(parameters.StoreId, ct) is not { } store)
        {
            result.AddErrorMessage(StoreNotFound);
            return result;
        }

        return StoreMetadataChanges.Apply(store, parameters, result) is { } target
            ? await service.UpdateStoreMetadataAsync(target, ct)
            : result;
    }

    public static async Task<CrudResult<List<MerchelloStoreDomain>>> ChangeStoreDomainsAsync(
        IMerchelloMultiStoreService service,
        ChangeStoreDomainsParameters parameters,
        CancellationToken ct)
    {
        var result = new CrudResult<List<MerchelloStoreDomain>>();
        if (await service.GetStoreByIdAsync(parameters.StoreId, ct) is not { } store)
        {
            result.AddErrorMessage(StoreNotFound);
            return result;
        }

        // Copies, because the service may keep this store in its cache
        var storeFactory = new MerchelloStoreFactory();
        var domains = (store.Domains ?? [])
            .Select(d =>
            {
                var copy = storeFactory.CreateDomain(store.Id, d.UmbracoRootKey, d.Hostname, d.PathPrefix, d.Culture, d.IsPrimary);
                copy.Id = d.Id;
                return copy;
            })
            .ToList();

        // Setting all domains checks the addresses of the other stores
        if (!StoreDomainChanges.Apply(domains, parameters, storeFactory, _ => null, result))
        {
            return result;
        }

        return await service.SetStoreDomainsAsync(
            store.Id,
            domains
                .Select(d => new StoreDomainInput
                {
                    UmbracoRootKey = d.UmbracoRootKey,
                    Hostname = d.Hostname,
                    PathPrefix = d.PathPrefix,
                    Culture = d.Culture,
                    IsPrimary = d.IsPrimary
                })
                .ToList(),
            ct);
    }

    public static async Task<CrudResult<bool>> ChangeStoreProductsAsync(
        IMerchelloMultiStoreService service,
        ChangeStoreProductsParameters parameters,
        CancellationToken ct) =>
        await service.GetStoreByIdAsync(parameters.StoreId, ct) is { } store
            ? await service.SetStoreProductsAsync(
                store.Id,
                parameters.RestrictCatalogToAssignedProducts ?? store.RestrictCatalogToAssignedProducts,
                Change(await service.GetStoreProductIdsAsync(store.Id, ct), parameters.AddProductRootIds, parameters.RemoveProductRootIds),
                ct)
            : CreateStoreNotFound();

    public static async Task<CrudResult<bool>> ChangeStoreWarehousesAsync(
        IMerchelloMultiStoreService service,
        ChangeStoreWarehousesParameters parameters,
        CancellationToken ct) =>
        await service.GetStoreByIdAsync(parameters.StoreId, ct) is { } store
            ? await service.SetStoreWarehousesAsync(
                store.Id,
                parameters.RestrictWarehousesToAssigned ?? store.RestrictWarehousesToAssigned,
                Change(await service.GetStoreWarehouseIdsAsync(store.Id, ct), parameters.AddWarehouseIds, parameters.RemoveWarehouseIds),
                ct)
            : CreateStoreNotFound();

    public static async Task<CrudResult<bool>> ChangeProductStoresAsync(
        IMerchelloMultiStoreService service,
        ChangeProductStoresParameters parameters,
        CancellationToken ct) =>
        await service.SetProductStoreAssignmentsAsync(
            parameters.ProductRootId,
            Change(await service.GetProductStoreIdsAsync(parameters.ProductRootId, ct), parameters.AddStoreIds, parameters.RemoveStoreIds),
            ct);

    private static List<Guid> Change(IEnumerable<Guid> current, IReadOnlyCollection<Guid> added, IReadOnlyCollection<Guid> removed) =>
        [.. current.Except(removed).Union(added)];

    private static CrudResult<bool> CreateStoreNotFound()
    {
        var result = new CrudResult<bool>();
        result.AddErrorMessage(StoreNotFound);
        return result;
    }

    private static void CopyMessages<TFrom, TTo>(CrudResult<TFrom> from, CrudResult<TTo> to)
    {
        foreach (var message in from.Messages)
        {
            to.Messages.Add(message);
        }
    }
}
