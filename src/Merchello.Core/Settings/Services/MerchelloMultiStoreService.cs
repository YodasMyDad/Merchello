using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Email.Models;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Settings.Services;

public class MerchelloMultiStoreService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    MerchelloStoreFactory storeFactory,
    ICacheService cacheService,
    IOptionsMonitor<MerchelloSettings> settingsMonitor,
    ILogger<MerchelloMultiStoreService> logger,
    IServiceProvider? serviceProvider = null) : IMerchelloMultiStoreService
{
    private const string DirectoryCacheKey = $"{Constants.CacheKeys.StoreDirectoryPrefix}directory";
    private const int MaxAssignmentAttempts = 3;
    private static readonly TimeSpan DirectoryTtl = TimeSpan.FromMinutes(10);

    public async Task<List<MerchelloStore>> GetAllStoresAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        var all = await GetCachedDirectoryAsync(ct);
        return includeInactive
            ? all
            : all.Where(s => s.IsActive).ToList();
    }

    public async Task<MerchelloStore?> GetStoreByIdAsync(Guid storeId, CancellationToken ct = default)
    {
        if (storeId == Guid.Empty)
        {
            return await GetDefaultStoreAsync(ct);
        }

        var all = await GetCachedDirectoryAsync(ct);
        return all.FirstOrDefault(s => s.Id == storeId);
    }

    public async Task<MerchelloStore?> GetStoreByKeyAsync(string storeKey, CancellationToken ct = default)
    {
        var normalized = MerchelloStoreFactory.NormalizeStoreKey(storeKey);
        var all = await GetCachedDirectoryAsync(ct);
        return all.FirstOrDefault(s => string.Equals(s.StoreKey, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<MerchelloStore?> GetDefaultStoreAsync(CancellationToken ct = default)
    {
        var all = await GetCachedDirectoryAsync(ct);
        return all.FirstOrDefault(s => s.IsDefault)
            ?? all.FirstOrDefault(s => string.Equals(s.StoreKey, Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault();
    }

    public async Task<(MerchelloStore? Store, bool IsMultiStoreActive)> ResolveStoreAsync(
        string? explicitStoreToken,
        Guid? umbracoRootKey,
        string? host,
        string? path,
        CancellationToken ct = default)
    {
        var activeStores = await GetAllStoresAsync(includeInactive: false, ct);
        var isMultiStore = activeStores.Count > 1;
        if (activeStores.Count == 0)
        {
            return (null, false);
        }

        // 1. Explicit header / query token (GUID or StoreKey)
        if (!string.IsNullOrWhiteSpace(explicitStoreToken))
        {
            var trimmed = explicitStoreToken.Trim();
            if (Guid.TryParse(trimmed, out var explicitId))
            {
                var byId = activeStores.FirstOrDefault(s => s.Id == explicitId);
                if (byId != null)
                {
                    return (byId, isMultiStore);
                }
            }

            var byKey = activeStores.FirstOrDefault(s =>
                string.Equals(s.StoreKey, trimmed, StringComparison.OrdinalIgnoreCase));
            if (byKey != null)
            {
                return (byKey, isMultiStore);
            }
        }

        // 2. Umbraco content root node key binding
        if (umbracoRootKey.HasValue && umbracoRootKey.Value != Guid.Empty)
        {
            var byRoot = activeStores.FirstOrDefault(s =>
                s.Domains.Any(d => d.UmbracoRootKey == umbracoRootKey.Value));
            if (byRoot != null)
            {
                return (byRoot, isMultiStore);
            }
        }

        // 3. Hostname (+ longest matching optional PathPrefix) or path-prefix-only binding
        var normalizedPath = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (!string.IsNullOrWhiteSpace(host))
        {
            var normalizedHost = host.Trim().ToLowerInvariant();
            var hostWithoutPort = normalizedHost.Contains(':')
                ? normalizedHost.Split(':')[0]
                : normalizedHost;

            var hostCandidate = activeStores
                .SelectMany(s => s.Domains.Select(d => (Store: s, Domain: d)))
                .Where(x => !string.IsNullOrWhiteSpace(x.Domain.Hostname) &&
                            !string.Equals(x.Domain.Hostname.Trim(), "*", StringComparison.Ordinal) &&
                            (string.Equals(x.Domain.Hostname, normalizedHost, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(x.Domain.Hostname, hostWithoutPort, StringComparison.OrdinalIgnoreCase)))
                .Where(x => MatchesPathPrefix(normalizedPath, x.Domain.PathPrefix))
                .OrderByDescending(x => x.Domain.PathPrefix?.Length ?? 0)
                .ThenByDescending(x => x.Domain.IsPrimary)
                .FirstOrDefault();

            if (hostCandidate.Store != null)
            {
                return (hostCandidate.Store, isMultiStore);
            }
        }

        // 3b. Host-agnostic PathPrefix binding (blank or '*' hostname so /uk, /eu work across localhost, staging, and prod)
        var prefixCandidate = activeStores
            .SelectMany(s => s.Domains.Select(d => (Store: s, Domain: d)))
            .Where(x => (string.IsNullOrWhiteSpace(x.Domain.Hostname) ||
                         string.Equals(x.Domain.Hostname.Trim(), "*", StringComparison.Ordinal)) &&
                        !string.IsNullOrWhiteSpace(x.Domain.PathPrefix) &&
                        MatchesPathPrefix(normalizedPath, x.Domain.PathPrefix))
            .OrderByDescending(x => x.Domain.PathPrefix!.Length)
            .ThenByDescending(x => x.Domain.IsPrimary)
            .FirstOrDefault();

        if (prefixCandidate.Store != null)
        {
            return (prefixCandidate.Store, isMultiStore);
        }

        // 4. Fallback to Default store
        var fallback = activeStores.FirstOrDefault(s => s.IsDefault)
            ?? activeStores.FirstOrDefault(s => string.Equals(s.StoreKey, Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase))
            ?? activeStores[0];

        return (fallback, isMultiStore);
    }

    public async Task<int> GetActiveStoreCountAsync(CancellationToken ct = default)
    {
        var active = await GetAllStoresAsync(includeInactive: false, ct);
        return active.Count;
    }

    public async Task<CrudResult<MerchelloStore>> CreateStoreAsync(
        CreateStoreParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<MerchelloStore>();

        if (string.IsNullOrWhiteSpace(parameters.DisplayName))
        {
            result.AddErrorMessage("Store display name is required.");
            return result;
        }

        var normalizedKey = MerchelloStoreFactory.NormalizeStoreKey(parameters.StoreKey);
        if (string.IsNullOrWhiteSpace(normalizedKey) ||
            string.Equals(normalizedKey, Constants.MultiStore.AllStoresScopeToken, StringComparison.OrdinalIgnoreCase))
        {
            result.AddErrorMessage("Invalid store key.");
            return result;
        }

        // Ensure default store row exists in DB before creating a second store so existing single-store installs transition cleanly
        await EnsureDefaultStorePersistedAsync(ct);

        MerchelloStore? cloneSource = null;
        if (parameters.CloneFromStoreId.HasValue)
        {
            cloneSource = await GetStoreByIdAsync(parameters.CloneFromStoreId.Value, ct);
            if (cloneSource == null)
            {
                result.AddErrorMessage("Source store for cloning was not found.");
                return result;
            }
        }

        var defaultCurrency = string.IsNullOrWhiteSpace(parameters.StoreCurrencyCode)
            ? cloneSource?.StoreCurrencyCode ?? settingsMonitor.CurrentValue.StoreCurrencyCode
            : parameters.StoreCurrencyCode;
        var defaultCountry = string.IsNullOrWhiteSpace(parameters.DefaultShippingCountry)
            ? cloneSource?.DefaultShippingCountry ?? settingsMonitor.CurrentValue.DefaultShippingCountry
            : parameters.DefaultShippingCountry;

        MerchelloStore? createdStore = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var keyExists = await db.MerchelloStores
                    .AnyAsync(s => s.StoreKey == normalizedKey, ct);
                if (keyExists)
                {
                    result.AddErrorMessage($"A store with key '{normalizedKey}' already exists.");
                    return false;
                }

                var maxSort = await db.MerchelloStores
                    .Select(s => (int?)s.SortOrder)
                    .ToListAsync(ct);
                var nextSort = maxSort.Count > 0 ? (maxSort.Max() ?? 0) + 1 : 0;

                var store = storeFactory.CreateStore(
                    storeKey: normalizedKey,
                    displayName: parameters.DisplayName,
                    storeCurrencyCode: defaultCurrency ?? "USD",
                    defaultShippingCountry: defaultCountry,
                    storeMode: parameters.StoreMode,
                    isDefault: false,
                    sortOrder: nextSort,
                    cloneSource: cloneSource);

                db.MerchelloStores.Add(store);

                if (parameters.UmbracoRootKey.HasValue ||
                    !string.IsNullOrWhiteSpace(parameters.Hostname) ||
                    !string.IsNullOrWhiteSpace(parameters.PathPrefix))
                {
                    var domain = storeFactory.CreateDomain(
                        store.Id,
                        parameters.UmbracoRootKey,
                        parameters.Hostname,
                        parameters.PathPrefix,
                        parameters.Culture,
                        isPrimary: true);

                    var otherDomains = await db.MerchelloStoreDomains.AsNoTracking().ToListAsync(ct);
                    if (HasDomainConflict(otherDomains, domain, out var conflictMessage))
                    {
                        result.AddErrorMessage(conflictMessage);
                        return false;
                    }

                    db.MerchelloStoreDomains.Add(domain);
                }

                // Safely clone non-secret templates, custom order statuses, and email configurations (NEVER orders, customers, or provider secrets)
                var clonedReasonCount = 0;
                if (cloneSource != null)
                {
                    clonedReasonCount = await CloneStoreArtifactsAsync(db, cloneSource, store.Id, ct);
                }

                // Always ensure a brand-new store starts with active default return reasons immediately (no app restart required)
                if (clonedReasonCount == 0)
                {
                    foreach (var defaultReason in storeFactory.CreateDefaultReturnReasons(store.Id))
                    {
                        db.ReturnReasons.Add(defaultReason);
                    }
                }

                await db.SaveChangesAsync(ct);
                createdStore = store;
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await InvalidateStoreCachesAsync(createdStore?.Id, ct);

        result.ResultObject = await GetStoreByIdAsync(createdStore!.Id, ct) ?? createdStore;
        return result;
    }

    public async Task<CrudResult<MerchelloStore>> UpdateStoreMetadataAsync(
        UpdateStoreMetadataParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<MerchelloStore>();
        if (string.IsNullOrWhiteSpace(parameters.DisplayName))
        {
            result.AddErrorMessage("Display name is required.");
            return result;
        }

        return await SaveStoreMetadataAsync(parameters.StoreId, _ => parameters, choosesDefault: false, result, ct);
    }

    public async Task<CrudResult<MerchelloStore>> ChangeStoreMetadataAsync(
        ChangeStoreMetadataParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<MerchelloStore>();
        return await SaveStoreMetadataAsync(
            parameters.StoreId,
            store => StoreMetadataChanges.Apply(store, parameters, result),
            StoreMetadataChanges.ChoosesDefaultStore(parameters),
            result,
            ct);
    }

    /// <param name="choosesDefault">
    /// True when an administrator asks for this default store, also when it is one already. That repairs a shop with two.
    /// </param>
    private async Task<CrudResult<MerchelloStore>> SaveStoreMetadataAsync(
        Guid storeId,
        Func<MerchelloStore, UpdateStoreMetadataParameters?> getTarget,
        bool choosesDefault,
        CrudResult<MerchelloStore> result,
        CancellationToken ct)
    {
        HashSet<Guid> changedStoreIds = [storeId];
        var ok = await SaveAsync("Saving store details", async db =>
        {
            // All stores: choosing a default store also changes the old one. Two of these saves that each held their
            // own store and then needed the other one would be a deadlock.
            await StoreRowLock.LockAsync(db, _ => true, ct);
            var store = await db.MerchelloStores.FirstOrDefaultAsync(s => s.Id == storeId, ct);
            if (store == null)
            {
                result.AddErrorMessage("Store not found.");
                return false;
            }

            var parameters = getTarget(store);
            if (parameters == null)
            {
                return false;
            }

            if (store.IsDefault && !parameters.IsActive)
            {
                result.AddErrorMessage("The default store cannot be archived or deactivated.");
                return false;
            }

            store.DisplayName = parameters.DisplayName.Trim();
            if (string.IsNullOrWhiteSpace(store.StoreName))
            {
                store.StoreName = store.DisplayName;
            }

            store.IsActive = parameters.IsActive;
            store.SortOrder = parameters.SortOrder;
            if (parameters.StoreMode.HasValue)
            {
                store.StoreMode = parameters.StoreMode.Value;
            }

            if (parameters.AllowedUserGroupKeys != null)
            {
                store.AllowedUserGroupKeys = parameters.AllowedUserGroupKeys
                    .Where(g => g != Guid.Empty)
                    .Distinct()
                    .ToList();
            }

            if (parameters.IsDefault && (choosesDefault || !store.IsDefault))
            {
                var currentDefaults = await db.MerchelloStores
                    .Where(s => s.IsDefault && s.Id != store.Id)
                    .ToListAsync(ct);
                if (await DescribeAccountChangeAsync(db, store, currentDefaults, ct) is { } accountChange)
                {
                    result.AddErrorMessage(accountChange);
                    return false;
                }

                foreach (var prev in currentDefaults)
                {
                    prev.IsDefault = false;
                    prev.DateUpdatedUtc = DateTime.UtcNow;
                    changedStoreIds.Add(prev.Id);
                }

                store.IsDefault = true;
                store.IsActive = true;

                // The first store of the shop keeps its records from before there were several stores
                var firstStore = await db.MerchelloStores
                                     .FirstOrDefaultAsync(s => s.StoreKey == Constants.MultiStore.DefaultStoreKey, ct)
                                 ?? currentDefaults.OrderBy(s => s.SortOrder).FirstOrDefault();
                if (firstStore != null && firstStore.Id != store.Id)
                {
                    changedStoreIds.Add(firstStore.Id);
                    var duplicates = await StorelessRecords.AssignAsync(db, firstStore.Id, ct);
                    if (duplicates.Count > 0)
                    {
                        result.AddErrorMessage(
                            $"'{store.DisplayName}' cannot become the default store yet. '{firstStore.DisplayName}' has these twice, " +
                            $"once from before there were several stores: {string.Join(", ", duplicates)}. " +
                            "Rename or delete one of each and try again.");
                        return false;
                    }
                }
            }

            store.DateUpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

        if (!ok)
        {
            return result;
        }

        foreach (var changedStoreId in changedStoreIds)
        {
            await InvalidateStoreCachesAsync(changedStoreId, ct);
        }

        result.ResultObject = await GetStoreByIdAsync(storeId, ct);
        return result;
    }

    /// <summary>
    /// The default store always uses the global provider settings. So a store with provider settings of its own would start
    /// to use other accounts the moment it becomes, or no longer is, the default store.
    /// </summary>
    /// <returns>What has to be done first, or null.</returns>
    private static async Task<string?> DescribeAccountChangeAsync(
        MerchelloDbContext db,
        MerchelloStore newDefault,
        IReadOnlyCollection<MerchelloStore> oldDefaults,
        CancellationToken ct)
    {
        List<MerchelloStore> changing = newDefault.IsDefault ? [.. oldDefaults] : [newDefault, .. oldDefaults];
        var storeIds = changing.Select(s => (Guid?)s.Id).ToList();
        var own = (await db.ProviderConfigurations
                .AsNoTracking()
                .Where(c => storeIds.Contains(c.StoreId))
                .Select(c => new { c.StoreId, c.DisplayName, c.ProviderKey })
                .ToListAsync(ct))
            .ToLookup(c => c.StoreId, c => FormatProviderDisplayName(c.DisplayName, c.ProviderKey));
        if (changing.FirstOrDefault(s => own.Contains(s.Id)) is not { } store)
        {
            return null;
        }

        var providers = string.Join(", ", own[store.Id].Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
        var change = store == newDefault
            ? $"'{store.DisplayName}' cannot become the default store yet. It has provider settings of its own ({providers}), and the default store always uses the global ones, so its payments, orders and quotes would go to other accounts."
            : $"The default store cannot be changed yet. '{store.DisplayName}' has provider settings of its own that it does not use while it is the default store ({providers}). It would go back to those accounts.";
        return $"{change} Revert them to Global on the Provider Overrides tab of '{store.DisplayName}' first.";
    }

    public async Task<CrudResult<bool>> ArchiveStoreAsync(Guid storeId, CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var store = await db.MerchelloStores.FirstOrDefaultAsync(s => s.Id == storeId, ct);
                if (store == null)
                {
                    result.AddErrorMessage("Store not found.");
                    return false;
                }

                if (store.IsDefault || string.Equals(store.StoreKey, Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase))
                {
                    result.AddErrorMessage("Cannot archive the default store.");
                    return false;
                }

                store.IsActive = false;
                store.DateUpdatedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!ok)
            {
                return result;
            }

            scope.Complete();
        }

        await InvalidateStoreCachesAsync(storeId, ct);
        result.ResultObject = true;
        return result;
    }

    public async Task<StoreOpenBusinessDto> GetOpenBusinessAsync(Guid storeId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var business = await scope.ExecuteWithContextAsync(async db => new StoreOpenBusinessDto
        {
            OpenOrderCount = await db.Invoices.CountAsync(
                i => i.StoreId == storeId && !i.IsDeleted && !i.IsCancelled &&
                     i.Orders!.Any(o => o.Status != OrderStatus.Shipped && o.Status != OrderStatus.Completed && o.Status != OrderStatus.Cancelled),
                ct),
            ActiveSubscriptionCount = await db.Subscriptions.CountAsync(
                s => s.StoreId == storeId && s.Status != SubscriptionStatus.Cancelled && s.Status != SubscriptionStatus.Ended,
                ct)
        });
        scope.Complete();
        return business;
    }

    public async Task<CrudResult<List<MerchelloStoreDomain>>> SetStoreDomainsAsync(
        Guid storeId,
        List<StoreDomainInput> domains,
        CancellationToken ct = default)
    {
        var result = new CrudResult<List<MerchelloStoreDomain>>();
        List<MerchelloStoreDomain> savedDomains = [];

        var ok = await SaveAsync("Saving store domains", async db =>
        {
            savedDomains = [];
            await StoreRowLock.LockAsync(db, s => s.Id == storeId, ct);
            var exists = await db.MerchelloStores.AnyAsync(s => s.Id == storeId, ct);
            if (!exists)
            {
                result.AddErrorMessage("Store not found.");
                return false;
            }

            var validInputs = domains
                .Where(d => d.UmbracoRootKey.HasValue ||
                            !string.IsNullOrWhiteSpace(d.Hostname) ||
                            !string.IsNullOrWhiteSpace(d.PathPrefix))
                .ToList();

            var otherStoreDomains = await db.MerchelloStoreDomains
                .AsNoTracking()
                .Where(d => d.StoreId != storeId)
                .ToListAsync(ct);

            var candidateEntities = new List<MerchelloStoreDomain>(validInputs.Count);
            var hasPrimary = validInputs.Any(d => d.IsPrimary);
            for (var i = 0; i < validInputs.Count; i++)
            {
                var input = validInputs[i];
                var entity = storeFactory.CreateDomain(
                    storeId,
                    input.UmbracoRootKey,
                    input.Hostname,
                    input.PathPrefix,
                    input.Culture,
                    isPrimary: input.IsPrimary || (!hasPrimary && i == 0));

                if (HasDomainConflict(otherStoreDomains, entity, out var conflictMessage))
                {
                    result.AddErrorMessage(conflictMessage);
                    return false;
                }

                candidateEntities.Add(entity);
            }

            var existing = await db.MerchelloStoreDomains
                .Where(d => d.StoreId == storeId)
                .ToListAsync(ct);
            if (existing.Count > 0)
            {
                db.MerchelloStoreDomains.RemoveRange(existing);
            }

            foreach (var entity in candidateEntities)
            {
                db.MerchelloStoreDomains.Add(entity);
                savedDomains.Add(entity);
            }

            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

        if (!ok)
        {
            return result;
        }

        await InvalidateStoreCachesAsync(storeId, ct);
        result.ResultObject = savedDomains;
        return result;
    }

    public async Task<CrudResult<List<MerchelloStoreDomain>>> ChangeStoreDomainsAsync(
        ChangeStoreDomainsParameters parameters,
        CancellationToken ct = default)
    {
        var storeId = parameters.StoreId;
        var result = new CrudResult<List<MerchelloStoreDomain>>();
        List<MerchelloStoreDomain> domains = [];

        var ok = await SaveAsync("Saving store domains", async db =>
        {
            await StoreRowLock.LockAsync(db, s => s.Id == storeId, ct);
            if (!await db.MerchelloStores.AnyAsync(s => s.Id == storeId, ct))
            {
                result.AddErrorMessage("Store not found.");
                return false;
            }

            var otherStoreDomains = await db.MerchelloStoreDomains
                .AsNoTracking()
                .Where(d => d.StoreId != storeId)
                .ToListAsync(ct);
            domains = await db.MerchelloStoreDomains
                .Where(d => d.StoreId == storeId)
                .OrderBy(d => d.DateCreatedUtc)
                .ToListAsync(ct);

            var before = domains.ToList();
            if (!StoreDomainChanges.Apply(
                    domains,
                    parameters,
                    storeFactory,
                    domain => HasDomainConflict(otherStoreDomains, domain, out var message) ? message : null,
                    result))
            {
                return false;
            }

            db.MerchelloStoreDomains.RemoveRange(before.Except(domains));
            db.MerchelloStoreDomains.AddRange(domains.Except(before));
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

        if (!ok)
        {
            return result;
        }

        await InvalidateStoreCachesAsync(storeId, ct);
        result.ResultObject = domains;
        return result;
    }

    public async Task<List<Guid>> GetStoreProductIdsAsync(Guid storeId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var ids = await scope.ExecuteWithContextAsync(async db =>
            await db.MerchelloStoreProducts
                .AsNoTracking()
                .Where(sp => sp.StoreId == storeId)
                .Select(sp => sp.ProductRootId)
                .ToListAsync(ct));
        scope.Complete();
        return ids;
    }

    public async Task<List<StoreAssignedProductSummaryDto>> GetStoreAssignedProductsAsync(
        Guid storeId,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var products = await scope.ExecuteWithContextAsync(async db =>
            await (from sp in db.MerchelloStoreProducts.AsNoTracking()
                   join pr in db.RootProducts.AsNoTracking() on sp.ProductRootId equals pr.Id
                   where sp.StoreId == storeId
                   orderby pr.RootName
                   select new StoreAssignedProductSummaryDto
                   {
                       ProductRootId = pr.Id,
                       Name = pr.RootName ?? string.Empty,
                       Sku = pr.Products
                           .OrderByDescending(p => p.Default)
                           .ThenBy(p => p.Sku)
                           .Select(p => p.Sku)
                           .FirstOrDefault(),
                       ProductTypeName = pr.ProductType != null ? pr.ProductType.Name : null
                   }).ToListAsync(ct));
        scope.Complete();
        return products;
    }

    public Task<CrudResult<bool>> SetStoreProductsAsync(
        Guid storeId,
        bool restrictCatalogToAssignedProducts,
        List<Guid> productRootIds,
        CancellationToken ct = default) =>
        SaveStoreProductsAsync(storeId, restrictCatalogToAssignedProducts, productRootIds, removeIds: null, ct);

    public Task<CrudResult<bool>> ChangeStoreProductsAsync(
        ChangeStoreProductsParameters parameters,
        CancellationToken ct = default) =>
        SaveStoreProductsAsync(
            parameters.StoreId,
            parameters.RestrictCatalogToAssignedProducts,
            parameters.AddProductRootIds,
            parameters.RemoveProductRootIds,
            ct);

    /// <param name="removeIds">Null removes everything that is not in <paramref name="addIds"/>.</param>
    private async Task<CrudResult<bool>> SaveStoreProductsAsync(
        Guid storeId,
        bool? restrictCatalogToAssignedProducts,
        IReadOnlyCollection<Guid> addIds,
        IReadOnlyCollection<Guid>? removeIds,
        CancellationToken ct)
    {
        var result = new CrudResult<bool>();
        HashSet<Guid> changedProductRootIds = [];
        var ok = await SaveAssignmentsAsync(async db =>
        {
            await StoreRowLock.LockAsync(db, s => s.Id == storeId, ct);
            var store = await db.MerchelloStores.FirstOrDefaultAsync(s => s.Id == storeId, ct);
            if (store == null)
            {
                result.AddErrorMessage("Store not found.");
                return false;
            }

            store.RestrictCatalogToAssignedProducts = restrictCatalogToAssignedProducts ?? store.RestrictCatalogToAssignedProducts;
            store.DateUpdatedUtc = DateTime.UtcNow;

            var existing = await db.MerchelloStoreProducts
                .Where(sp => sp.StoreId == storeId)
                .ToListAsync(ct);
            var (added, removed) = GetAssignmentChanges(existing.Select(sp => sp.ProductRootId), addIds, removeIds);
            if (added.Count > 0)
            {
                var known = await db.RootProducts.Where(p => added.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct);
                if (known.Count < added.Count)
                {
                    result.AddErrorMessage("One of the chosen products no longer exists. Nothing was saved. Reload the store and choose the products again.");
                    return false;
                }
            }

            db.MerchelloStoreProducts.RemoveRange(existing.Where(sp => removed.Contains(sp.ProductRootId)));
            db.MerchelloStoreProducts.AddRange(added.Select(id => storeFactory.CreateStoreProduct(storeId, id)));
            await db.SaveChangesAsync(ct);
            changedProductRootIds = [.. added, .. removed];
            return true;
        }, ct);

        if (!ok)
        {
            return result;
        }

        await InvalidateStoreCachesAsync(storeId, ct);
        await SyncSearchIndexForStoreProductsAsync(changedProductRootIds, ct);
        result.ResultObject = true;
        return result;
    }

    /// <summary>
    /// Compares with the assignments as they are now, so an assignment made by somebody else is only removed when the
    /// caller names it.
    /// </summary>
    private static (List<Guid> Added, HashSet<Guid> Removed) GetAssignmentChanges(
        IEnumerable<Guid> existingIds,
        IReadOnlyCollection<Guid> addIds,
        IReadOnlyCollection<Guid>? removeIds)
    {
        var existing = existingIds.ToHashSet();
        var target = addIds.Where(id => id != Guid.Empty).Distinct().ToList();
        var removed = existing
            .Where(id => !target.Contains(id) && (removeIds == null || removeIds.Contains(id)))
            .ToHashSet();
        return (target.Where(id => !existing.Contains(id)).ToList(), removed);
    }

    /// <summary>
    /// Runs the save again when a product, warehouse or store in it was added or removed at the same moment.
    /// </summary>
    private async Task<bool> SaveAssignmentsAsync(Func<MerchelloDbContext, Task<bool>> saveAsync, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SaveAsync("Saving store assignments", saveAsync, ct);
            }
            catch (DbUpdateException ex) when (attempt < MaxAssignmentAttempts && !TransientDatabaseRetry.IsSqlServerDeadlock(ex))
            {
                logger.LogWarning(ex, "Store assignments changed during a save. Trying again.");
            }
        }
    }

    /// <summary>
    /// Saves in a transaction of its own, and does all of it again after a deadlock on SQL Server. Returns false, with
    /// nothing saved, when <paramref name="saveAsync"/> does.
    /// </summary>
    /// <param name="saveAsync">
    /// Can run more than once, so it reads everything it needs itself. It locks the stores (<see cref="StoreRowLock"/>)
    /// before it writes.
    /// </param>
    private async Task<bool> SaveAsync(string operationName, Func<MerchelloDbContext, Task<bool>> saveAsync, CancellationToken ct)
    {
        var isSaved = false;
        await TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                isSaved = await scope.ExecuteWriteWithContextAsync(saveAsync);
                if (isSaved)
                {
                    scope.Complete();
                }
            },
            logger,
            operationName,
            ct,
            retriesSqliteLocks: false);
        return isSaved;
    }

    public async Task<CrudResult<bool>> AssignProductToStoreAsync(
        Guid storeId,
        Guid productRootId,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (storeId == Guid.Empty || productRootId == Guid.Empty)
        {
            result.ResultObject = true;
            return result;
        }

        var inserted = false;
        try
        {
            await SaveAsync("Assigning a product to a store", async db =>
            {
                inserted = false;
                var restrictCatalog = await db.MerchelloStores
                    .AsNoTracking()
                    .Where(s => s.Id == storeId)
                    .Select(s => (bool?)s.RestrictCatalogToAssignedProducts)
                    .FirstOrDefaultAsync(ct);

                if (restrictCatalog != true)
                {
                    return true;
                }

                await StoreRowLock.LockAsync(db, s => s.Id == storeId, ct);
                var alreadyExists = await db.MerchelloStoreProducts
                    .AsNoTracking()
                    .AnyAsync(sp => sp.StoreId == storeId && sp.ProductRootId == productRootId, ct);

                if (alreadyExists)
                {
                    return true;
                }

                db.MerchelloStoreProducts.Add(storeFactory.CreateStoreProduct(storeId, productRootId));
                await db.SaveChangesAsync(ct);
                inserted = true;
                return true;
            }, ct);
        }
        catch (DbUpdateException ex) when (!TransientDatabaseRetry.IsSqlServerDeadlock(ex))
        {
            // Concurrent assignment for the same (StoreId, ProductRootId) already succeeded
            inserted = false;
        }

        if (inserted)
        {
            await InvalidateStoreCachesAsync(storeId, ct);
            await SyncSearchIndexForStoreProductsAsync([productRootId], ct);
        }

        result.ResultObject = true;
        return result;
    }

    public async Task<List<Guid>> GetProductStoreIdsAsync(Guid productRootId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var ids = await scope.ExecuteWithContextAsync(async db =>
            await db.MerchelloStoreProducts
                .AsNoTracking()
                .Where(sp => sp.ProductRootId == productRootId)
                .Select(sp => sp.StoreId)
                .ToListAsync(ct));
        scope.Complete();
        return ids;
    }

    public Task<CrudResult<bool>> SetProductStoreAssignmentsAsync(
        Guid productRootId,
        List<Guid> storeIds,
        CancellationToken ct = default) =>
        SaveProductStoresAsync(productRootId, storeIds, removeIds: null, ct);

    public Task<CrudResult<bool>> ChangeProductStoresAsync(
        ChangeProductStoresParameters parameters,
        CancellationToken ct = default) =>
        SaveProductStoresAsync(parameters.ProductRootId, parameters.AddStoreIds, parameters.RemoveStoreIds, ct);

    /// <param name="removeIds">Null removes every store that is not in <paramref name="addIds"/>.</param>
    private async Task<CrudResult<bool>> SaveProductStoresAsync(
        Guid productRootId,
        IReadOnlyCollection<Guid> addIds,
        IReadOnlyCollection<Guid>? removeIds,
        CancellationToken ct)
    {
        var result = new CrudResult<bool>();
        var ok = await SaveAssignmentsAsync(async db =>
        {
            // All stores, because which ones this changes is only known after reading
            await StoreRowLock.LockAsync(db, _ => true, ct);
            var existing = await db.MerchelloStoreProducts
                .Where(sp => sp.ProductRootId == productRootId)
                .ToListAsync(ct);
            var (added, removed) = GetAssignmentChanges(existing.Select(sp => sp.StoreId), addIds, removeIds);
            if (added.Count > 0 &&
                (await db.MerchelloStores.Where(s => added.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct)).Count < added.Count)
            {
                result.AddErrorMessage("One of the chosen stores no longer exists. Nothing was saved. Reload the product and choose the stores again.");
                return false;
            }

            if (added.Count > 0 && !await db.RootProducts.AnyAsync(p => p.Id == productRootId, ct))
            {
                result.AddErrorMessage("The product no longer exists.");
                return false;
            }

            db.MerchelloStoreProducts.RemoveRange(existing.Where(sp => removed.Contains(sp.StoreId)));
            db.MerchelloStoreProducts.AddRange(added.Select(id => storeFactory.CreateStoreProduct(id, productRootId)));
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

        if (!ok)
        {
            return result;
        }

        await InvalidateStoreCachesAsync(null, ct);
        if (productRootId != Guid.Empty)
        {
            await SyncSearchIndexForStoreProductsAsync([productRootId], ct);
        }

        result.ResultObject = true;
        return result;
    }

    public async Task<List<Guid>> GetStoreWarehouseIdsAsync(Guid storeId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var ids = await scope.ExecuteWithContextAsync(async db =>
            await db.MerchelloStoreWarehouses
                .AsNoTracking()
                .Where(sw => sw.StoreId == storeId)
                .OrderBy(sw => sw.SortOrder)
                .Select(sw => sw.WarehouseId)
                .ToListAsync(ct));
        scope.Complete();
        return ids;
    }

    public Task<CrudResult<bool>> SetStoreWarehousesAsync(
        Guid storeId,
        bool restrictWarehousesToAssigned,
        List<Guid> warehouseIds,
        CancellationToken ct = default) =>
        SaveStoreWarehousesAsync(storeId, restrictWarehousesToAssigned, warehouseIds, removeIds: null, ct);

    public Task<CrudResult<bool>> ChangeStoreWarehousesAsync(
        ChangeStoreWarehousesParameters parameters,
        CancellationToken ct = default) =>
        SaveStoreWarehousesAsync(
            parameters.StoreId,
            parameters.RestrictWarehousesToAssigned,
            parameters.AddWarehouseIds,
            parameters.RemoveWarehouseIds,
            ct);

    /// <param name="removeIds">Null removes everything that is not in <paramref name="addIds"/>, and takes over its order.</param>
    private async Task<CrudResult<bool>> SaveStoreWarehousesAsync(
        Guid storeId,
        bool? restrictWarehousesToAssigned,
        IReadOnlyCollection<Guid> addIds,
        IReadOnlyCollection<Guid>? removeIds,
        CancellationToken ct)
    {
        var result = new CrudResult<bool>();
        var ok = await SaveAssignmentsAsync(async db =>
        {
            await StoreRowLock.LockAsync(db, s => s.Id == storeId, ct);
            var store = await db.MerchelloStores.FirstOrDefaultAsync(s => s.Id == storeId, ct);
            if (store == null)
            {
                result.AddErrorMessage("Store not found.");
                return false;
            }

            store.RestrictWarehousesToAssigned = restrictWarehousesToAssigned ?? store.RestrictWarehousesToAssigned;
            store.DateUpdatedUtc = DateTime.UtcNow;

            var existing = await db.MerchelloStoreWarehouses
                .Where(sw => sw.StoreId == storeId)
                .ToListAsync(ct);
            var (added, removed) = GetAssignmentChanges(existing.Select(sw => sw.WarehouseId), addIds, removeIds);
            if (added.Count > 0)
            {
                var known = await db.Warehouses.Where(w => added.Contains(w.Id)).Select(w => w.Id).ToListAsync(ct);
                if (known.Count < added.Count)
                {
                    result.AddErrorMessage("One of the chosen warehouses no longer exists. Nothing was saved. Reload the store and choose the warehouses again.");
                    return false;
                }
            }

            db.MerchelloStoreWarehouses.RemoveRange(existing.Where(sw => removed.Contains(sw.WarehouseId)));
            var kept = existing.Where(sw => !removed.Contains(sw.WarehouseId)).ToList();
            var nextSortOrder = kept.Count == 0 ? 0 : kept.Max(sw => sw.SortOrder) + 1;
            var assignments = kept
                .Concat(added.Select(id => storeFactory.CreateStoreWarehouse(storeId, id, nextSortOrder++)))
                .ToList();
            db.MerchelloStoreWarehouses.AddRange(assignments.Skip(kept.Count));

            if (removeIds == null)
            {
                var order = addIds.Where(id => id != Guid.Empty).Distinct().ToList();
                foreach (var assignment in assignments)
                {
                    assignment.SortOrder = order.IndexOf(assignment.WarehouseId);
                }
            }

            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

        if (!ok)
        {
            return result;
        }

        await InvalidateStoreCachesAsync(storeId, ct);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
        result.ResultObject = true;
        return result;
    }

    public async Task<List<StoreProviderOverrideSummaryDto>> GetStoreProviderOverridesAsync(
        Guid storeId,
        CancellationToken ct = default)
    {
        var store = await GetStoreByIdAsync(storeId, ct);
        var storeKey = store?.StoreKey ?? Constants.MultiStore.DefaultStoreKey;
        var isDefaultStore = store?.IsDefault == true;
        var storeRowSwitches = await GetStoreRowSwitchesAsync(storeId, ct);

        using var scope = efCoreScopeProvider.CreateScope();
        var overrides = await scope.ExecuteWithContextAsync(async db =>
        {
            var rows = await db.ProviderConfigurations
                .AsNoTracking()
                .Where(c => c.StoreId == null || c.StoreId == storeId)
                .Select(c => new
                {
                    c.Id,
                    c.StoreId,
                    ProviderType = EF.Property<string>(c, "ProviderType"),
                    c.ProviderKey,
                    c.DisplayName,
                    c.IsEnabled
                })
                .ToListAsync(ct);

            return rows
                .GroupBy(r => (r.ProviderType, r.ProviderKey), new ProviderKeyTupleComparer())
                .Select(g =>
                {
                    var globalRow = g.FirstOrDefault(r => !r.StoreId.HasValue);
                    var overrideRow = g.FirstOrDefault(r => r.StoreId == storeId);
                    // The default store always uses the global settings
                    var effective = isDefaultStore ? globalRow : overrideRow ?? globalRow;
                    var providerType = g.Key.ProviderType;
                    var providerKey = g.Key.ProviderKey;

                    string? webhookPath = providerType switch
                    {
                        ProviderConfigurationTypes.Payment => $"/umbraco/merchello/webhooks/payments/{providerKey}/{storeKey}",
                        ProviderConfigurationTypes.Fulfilment => $"/umbraco/merchello/webhooks/fulfilment/{providerKey}/{storeKey}",
                        _ => null
                    };

                    return new StoreProviderOverrideSummaryDto
                    {
                        ProviderType = providerType,
                        ProviderKey = providerKey,
                        DisplayName = FormatProviderDisplayName((effective ?? overrideRow)?.DisplayName, providerKey),
                        HasGlobalConfiguration = globalRow != null,
                        HasStoreOverride = overrideRow != null,
                        IsStoreOverrideUnused = isDefaultStore && overrideRow != null,
                        GlobalConfigurationId = globalRow?.Id,
                        StoreOverrideConfigurationId = overrideRow?.Id,
                        EffectiveIsEnabled = effective != null &&
                            storeRowSwitches.GetValueOrDefault(effective.Id, effective.IsEnabled),
                        StoreWebhookPath = webhookPath
                    };
                })
                .OrderBy(x => x.ProviderType, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        });
        scope.Complete();

        return overrides;
    }

    public async Task<CrudResult<bool>> RevertProviderOverrideAsync(
        Guid storeId,
        string providerType,
        string providerKey,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (storeId == Guid.Empty || string.IsNullOrWhiteSpace(providerType) || string.IsNullOrWhiteSpace(providerKey))
        {
            result.AddErrorMessage("StoreId, providerType, and providerKey are required.");
            return result;
        }

        if (string.Equals(providerType, ProviderConfigurationTypes.Fulfilment, StringComparison.OrdinalIgnoreCase) &&
            serviceProvider?.GetService<IFulfilmentProviderManager>() is { } fulfilmentProviders &&
            serviceProvider.GetService<IStoreContext>() is { } storeContext)
        {
            return await RevertFulfilmentOverrideAsync(fulfilmentProviders, storeContext, storeId, providerKey, ct);
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var removed = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var matches = await db.ProviderConfigurations
                    .Where(c => c.StoreId == storeId &&
                                EF.Property<string>(c, "ProviderType") == providerType &&
                                c.ProviderKey == providerKey)
                    .ToListAsync(ct);

                if (matches.Count == 0)
                {
                    result.AddErrorMessage("No store-specific override found for this provider.");
                    return false;
                }

                db.ProviderConfigurations.RemoveRange(matches);
                await db.SaveChangesAsync(ct);
                return true;
            });

            if (!removed)
            {
                return result;
            }

            scope.Complete();
        }

        await RefreshProviderManagerCacheAsync(providerType, CancellationToken.None);
        await InvalidateStoreCachesAsync(storeId, ct);
        result.ResultObject = true;
        return result;
    }

    /// <summary>
    /// Removes a fulfilment override through its manager, which keeps the store's orders at the account that holds them.
    /// </summary>
    private async Task<CrudResult<bool>> RevertFulfilmentOverrideAsync(
        IFulfilmentProviderManager fulfilmentProviders,
        IStoreContext storeContext,
        Guid storeId,
        string providerKey,
        CancellationToken ct)
    {
        var result = new CrudResult<bool>();
        Guid? overrideId;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            overrideId = await scope.ExecuteWithContextAsync(async db =>
                await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .Where(c => c.StoreId == storeId && c.ProviderKey == providerKey)
                    .Select(c => (Guid?)c.Id)
                    .FirstOrDefaultAsync(ct));
            scope.Complete();
        }

        var isRemoved = false;
        if (overrideId.HasValue)
        {
            using var storeScope = storeContext.BeginScope(storeId, storeKey: null, isDefaultStore: false, isMultiStoreActive: true);
            try
            {
                isRemoved = await fulfilmentProviders.DeleteConfigurationAsync(overrideId.Value, ct);
            }
            catch (FulfilmentAccountInUseException ex)
            {
                result.AddErrorMessage(ex.Message);
                return result;
            }
        }

        if (!isRemoved)
        {
            result.AddErrorMessage("No store-specific override found for this provider.");
            return result;
        }

        await InvalidateStoreCachesAsync(storeId, ct);
        result.ResultObject = true;
        return result;
    }

    /// <summary>
    /// Whether the store's own rows are really on, as the provider managers see it: a row can follow the switch of the
    /// global one. Rows of kinds with one active provider are not listed.
    /// </summary>
    private async Task<Dictionary<Guid, bool>> GetStoreRowSwitchesAsync(Guid storeId, CancellationToken ct)
    {
        if (serviceProvider?.GetService<IStoreContext>() is not { } storeContext)
        {
            return [];
        }

        using var storeScope = storeContext.BeginScope(storeId, storeKey: null, isDefaultStore: false, isMultiStoreActive: true);
        List<ProviderConfiguration?> rows = [];
        if (serviceProvider.GetService<IPaymentProviderManager>() is { } payments)
        {
            rows.AddRange((await payments.GetAvailableProvidersAsync(ct) ?? []).Select(p => p.Setting));
        }

        if (serviceProvider.GetService<IShippingProviderManager>() is { } shipping)
        {
            rows.AddRange((await shipping.GetProvidersAsync(ct) ?? []).Select(p => p.Configuration));
        }

        if (serviceProvider.GetService<IFulfilmentProviderManager>() is { } fulfilment)
        {
            rows.AddRange((await fulfilment.GetProvidersAsync(ct) ?? []).Select(p => p.Configuration));
        }

        return rows
            .OfType<ProviderConfiguration>()
            .Where(r => r.StoreId == storeId)
            .DistinctBy(r => r.Id)
            .ToDictionary(r => r.Id, r => r.IsEnabled);
    }

    private async Task RefreshProviderManagerCacheAsync(string providerType, CancellationToken ct)
    {
        if (serviceProvider == null)
        {
            return;
        }

        try
        {
            switch (providerType.Trim().ToLowerInvariant())
            {
                case ProviderConfigurationTypes.Payment:
                    var paymentProviderManager = serviceProvider.GetService<IPaymentProviderManager>();
                    if (paymentProviderManager != null)
                    {
                        await paymentProviderManager.RefreshCacheAsync(ct);
                    }
                    break;
                case ProviderConfigurationTypes.Shipping:
                    serviceProvider.GetService<IShippingProviderManager>()?.ClearCache();
                    break;
                case ProviderConfigurationTypes.Fulfilment:
                    serviceProvider.GetService<IFulfilmentProviderManager>()?.ClearCache();
                    break;
                case ProviderConfigurationTypes.Tax:
                    serviceProvider.GetService<ITaxProviderManager>()?.RefreshCache();
                    break;
                case ProviderConfigurationTypes.ExchangeRate:
                    serviceProvider.GetService<IExchangeRateProviderManager>()?.RefreshCache();
                    break;
                case ProviderConfigurationTypes.AddressLookup:
                    serviceProvider.GetService<IAddressLookupProviderManager>()?.RefreshCache();
                    break;
                case ProviderConfigurationTypes.Review:
                    serviceProvider.GetService<IReviewProviderManager>()?.RefreshCache();
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to refresh provider manager cache after reverting override for {ProviderType}.", providerType);
        }
    }

    public async Task<HashSet<Guid>?> GetAllowedProductRootIdsAsync(Guid storeId, CancellationToken ct = default)
    {
        if (storeId == Guid.Empty)
        {
            return null;
        }

        var store = await GetStoreByIdAsync(storeId, ct);
        if (store == null || !store.RestrictCatalogToAssignedProducts)
        {
            return null;
        }

        var cacheKey = StoreCacheKeyHelper.BuildKey(storeId, "catalog", "allowed-products");
        var ids = await cacheService.GetOrCreateAsync(
            cacheKey,
            async token => await GetStoreProductIdsAsync(storeId, token),
            DirectoryTtl,
            tags: [Constants.CacheTags.StoreDirectory, StoreCacheKeyHelper.BuildStoreTag(storeId)],
            cancellationToken: ct);

        return ids.ToHashSet();
    }

    public async Task<HashSet<Guid>?> GetAllowedWarehouseIdsAsync(Guid storeId, CancellationToken ct = default)
    {
        if (storeId == Guid.Empty)
        {
            return null;
        }

        var store = await GetStoreByIdAsync(storeId, ct);
        if (store == null || !store.RestrictWarehousesToAssigned)
        {
            return null;
        }

        var cacheKey = StoreCacheKeyHelper.BuildKey(storeId, "warehouses", "allowed-warehouses");
        var ids = await cacheService.GetOrCreateAsync(
            cacheKey,
            async token => await GetStoreWarehouseIdsAsync(storeId, token),
            DirectoryTtl,
            tags: [Constants.CacheTags.StoreDirectory, StoreCacheKeyHelper.BuildStoreTag(storeId)],
            cancellationToken: ct);

        return ids.ToHashSet();
    }

    public Task EnsureDefaultStoreExistsAsync(CancellationToken ct = default) =>
        EnsureDefaultStorePersistedAsync(ct);

    private async Task<List<MerchelloStore>> GetCachedDirectoryAsync(CancellationToken ct)
    {
        return await cacheService.GetOrCreateAsync(
            DirectoryCacheKey,
            async token =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var stores = await scope.ExecuteWithContextAsync(async db =>
                    await db.MerchelloStores
                        .AsNoTracking()
                        .Include(s => s.Domains)
                        .AsSplitQuery()
                        .OrderByDescending(s => s.IsDefault)
                        .ThenBy(s => s.SortOrder)
                        .ThenBy(s => s.DisplayName)
                        .ToListAsync(token));
                scope.Complete();

                // Self-heal legacy default store rows created before IsDefault was explicitly stamped
                if (stores.Count > 0 && !stores.Any(s => s.IsDefault))
                {
                    var fallbackDefault = stores.FirstOrDefault(s =>
                            string.Equals(s.StoreKey, Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase))
                        ?? stores.FirstOrDefault(s => s.IsActive)
                        ?? stores[0];
                    fallbackDefault.IsDefault = true;
                    if (string.IsNullOrWhiteSpace(fallbackDefault.DisplayName))
                    {
                        fallbackDefault.DisplayName = string.IsNullOrWhiteSpace(fallbackDefault.StoreName)
                            ? "Default Store"
                            : fallbackDefault.StoreName;
                    }

                    stores = stores
                        .OrderByDescending(s => s.IsDefault)
                        .ThenBy(s => s.SortOrder)
                        .ThenBy(s => s.DisplayName)
                        .ToList();
                }

                foreach (var store in stores)
                {
                    if (store.IsDefault && string.IsNullOrWhiteSpace(store.DisplayName))
                    {
                        store.DisplayName = string.IsNullOrWhiteSpace(store.StoreName)
                            ? "Default Store"
                            : store.StoreName;
                    }
                }

                return stores;
            },
            DirectoryTtl,
            tags: [Constants.CacheTags.StoreDirectory],
            cancellationToken: ct);
    }

    private async Task EnsureDefaultStorePersistedAsync(CancellationToken ct)
    {
        bool changed;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            changed = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var existingDefault = await db.MerchelloStores
                    .FirstOrDefaultAsync(s => s.IsDefault, ct);
                if (existingDefault != null)
                {
                    return false;
                }

                var keyDefault = await db.MerchelloStores
                    .FirstOrDefaultAsync(s => s.StoreKey == Constants.MultiStore.DefaultStoreKey, ct);
                if (keyDefault != null)
                {
                    keyDefault.IsDefault = true;
                    keyDefault.IsActive = true;
                    if (string.IsNullOrWhiteSpace(keyDefault.DisplayName))
                    {
                        keyDefault.DisplayName = string.IsNullOrWhiteSpace(keyDefault.StoreName)
                            ? "Default Store"
                            : keyDefault.StoreName;
                    }
                    keyDefault.DateUpdatedUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                    return true;
                }

                var configured = settingsMonitor.CurrentValue;
                var defaultStore = storeFactory.CreateStore(
                    storeKey: Constants.MultiStore.DefaultStoreKey,
                    displayName: string.IsNullOrWhiteSpace(configured.Store.Name) ? "Default Store" : configured.Store.Name,
                    storeCurrencyCode: configured.StoreCurrencyCode,
                    defaultShippingCountry: configured.DefaultShippingCountry,
                    storeMode: StoreMode.Simple,
                    isDefault: true,
                    sortOrder: 0);

                db.MerchelloStores.Add(defaultStore);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        if (changed)
        {
            MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();
            await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreDirectory, ct);
            await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
        }
    }

    private async Task<int> CloneStoreArtifactsAsync(
        MerchelloDbContext db,
        MerchelloStore sourceStore,
        Guid newStoreId,
        CancellationToken ct)
    {
        var sourceId = sourceStore.Id;
        var sourceIsDefault = sourceStore.IsDefault;
        var clonedReturnReasons = 0;

        try
        {
            var templates = await db.DocumentTemplates
                .AsNoTracking()
                .Where(t => sourceIsDefault ? (t.StoreId == null || t.StoreId == sourceId) : t.StoreId == sourceId)
                .ToListAsync(ct);

            foreach (var t in templates)
            {
                db.DocumentTemplates.Add(storeFactory.CloneDocumentTemplate(t, newStoreId));
            }

            var statuses = await db.CustomOrderStatuses
                .AsNoTracking()
                .Where(s => sourceIsDefault ? (s.StoreId == null || s.StoreId == sourceId) : s.StoreId == sourceId)
                .ToListAsync(ct);

            foreach (var s in statuses)
            {
                db.CustomOrderStatuses.Add(storeFactory.CloneCustomOrderStatus(s, newStoreId));
            }

            var emails = await db.EmailConfigurations
                .AsNoTracking()
                .Where(e => sourceIsDefault ? (e.StoreId == null || e.StoreId == sourceId) : e.StoreId == sourceId)
                .ToListAsync(ct);

            foreach (var e in emails)
            {
                db.EmailConfigurations.Add(storeFactory.CloneEmailConfiguration(e, newStoreId));
            }

            var reasons = await db.ReturnReasons
                .AsNoTracking()
                .Where(r => sourceIsDefault ? (r.StoreId == null || r.StoreId == sourceId) : r.StoreId == sourceId)
                .ToListAsync(ct);

            foreach (var r in reasons)
            {
                db.ReturnReasons.Add(storeFactory.CloneReturnReason(r, newStoreId));
                clonedReturnReasons++;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Partial error cloning non-transactional store artifacts from {SourceStoreId} to {NewStoreId}", sourceId, newStoreId);
        }

        return clonedReturnReasons;
    }

    private static bool HasDomainConflict(
        IReadOnlyList<MerchelloStoreDomain> otherDomains,
        MerchelloStoreDomain candidate,
        out string errorMessage)
    {
        if (candidate.UmbracoRootKey.HasValue && candidate.UmbracoRootKey.Value != Guid.Empty &&
            otherDomains.Any(d => d.UmbracoRootKey == candidate.UmbracoRootKey.Value))
        {
            errorMessage = $"Umbraco root node '{candidate.UmbracoRootKey.Value}' is already bound to another store.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(candidate.Hostname) || !string.IsNullOrWhiteSpace(candidate.PathPrefix))
        {
            var candidateHost = NormalizeConflictHost(candidate.Hostname);
            var candidatePrefix = NormalizeConflictPrefix(candidate.PathPrefix);

            if (otherDomains.Any(d =>
                    string.Equals(NormalizeConflictHost(d.Hostname), candidateHost, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(NormalizeConflictPrefix(d.PathPrefix), candidatePrefix, StringComparison.OrdinalIgnoreCase)))
            {
                var scopeDesc = string.IsNullOrEmpty(candidateHost)
                    ? candidatePrefix
                    : (string.IsNullOrEmpty(candidatePrefix) ? candidateHost : $"{candidateHost}{candidatePrefix}");
                errorMessage = $"Domain binding '{scopeDesc}' is already assigned to another store.";
                return true;
            }
        }

        errorMessage = string.Empty;
        return false;
    }

    private static string NormalizeConflictHost(string? hostname)
    {
        var trimmed = string.IsNullOrWhiteSpace(hostname) ? string.Empty : hostname.Trim().ToLowerInvariant();
        return trimmed == "*" ? string.Empty : trimmed;
    }

    internal static string NormalizeConflictPrefix(string? pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            return string.Empty;
        }

        var trimmed = "/" + pathPrefix.Trim().Trim('/').ToLowerInvariant();
        return trimmed == "/" ? string.Empty : trimmed;
    }

    private static bool MatchesPathPrefix(string normalizedPath, string? pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            return true;
        }

        var trimmedPrefix = "/" + pathPrefix.Trim().Trim('/');
        if (trimmedPrefix == "/")
        {
            return true;
        }

        if (normalizedPath.Equals(trimmedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedPath.StartsWith(trimmedPrefix + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatProviderDisplayName(string? displayName, string providerKey)
    {
        var candidate = !string.IsNullOrWhiteSpace(displayName) ? displayName.Trim() : providerKey.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return providerKey;
        }

        // Convert raw lowercase/hyphenated provider aliases (e.g. "frankfurter", "manual", "gift-card") into readable titles
        if (candidate.Equals(providerKey, StringComparison.OrdinalIgnoreCase) &&
            candidate.All(c => char.IsLower(c) || char.IsDigit(c) || c == '-' || c == '_'))
        {
            var words = candidate.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
            return string.Join(' ', words.Select(w => char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..] : string.Empty)));
        }

        return candidate;
    }

    private async Task SyncSearchIndexForStoreProductsAsync(
        IReadOnlyCollection<Guid> changedProductRootIds,
        CancellationToken ct)
    {
        await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);

        if (serviceProvider == null || changedProductRootIds.Count == 0)
        {
            return;
        }

        try
        {
            var searchService = serviceProvider.GetService<IProductSearchService>();
            if (searchService == null)
            {
                return;
            }

            if (changedProductRootIds.Count > 100)
            {
                await searchService.RebuildIndexAsync(ct);
                return;
            }

            foreach (var productRootId in changedProductRootIds)
            {
                await searchService.IndexProductAsync(productRootId, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to synchronize search index after store product assignment update.");
        }
    }

    private async Task InvalidateStoreCachesAsync(Guid? storeId, CancellationToken ct)
    {
        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();
        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreDirectory, ct);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.StoreSettings, ct);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.Sitemap, ct);
        if (storeId.HasValue && storeId.Value != Guid.Empty)
        {
            await cacheService.RemoveByTagAsync(StoreCacheKeyHelper.BuildStoreTag(storeId.Value), ct);
        }
    }

    private sealed class ProviderKeyTupleComparer : IEqualityComparer<(string ProviderType, string ProviderKey)>
    {
        public bool Equals((string ProviderType, string ProviderKey) x, (string ProviderType, string ProviderKey) y) =>
            string.Equals(x.ProviderType, y.ProviderType, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.ProviderKey, y.ProviderKey, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string ProviderType, string ProviderKey) obj) =>
            HashCode.Combine(
                obj.ProviderType.ToLowerInvariant(),
                obj.ProviderKey.ToLowerInvariant());
    }
}
