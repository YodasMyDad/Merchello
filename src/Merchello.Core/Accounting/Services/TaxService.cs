using System.Security.Cryptography;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.ShippingTaxOverride;
using Merchello.Core.Notifications.TaxGroup;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.EntityFrameworkCore;
using Merchello.Core.Caching.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

public class TaxService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMerchelloNotificationPublisher notificationPublisher,
    TaxGroupFactory taxGroupFactory,
    ICacheService cacheService,
    ILogger<TaxService> logger,
    IStoreContext? storeContext = null,
    IProviderSettingsProtector? providerSettingsProtector = null) : ITaxService
{
    private const string TaxCacheTag = Constants.CacheTags.Tax;

    /// <summary>
    /// Gets all tax groups
    /// </summary>
    public async Task<List<TaxGroup>> GetTaxGroups(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.TaxGroups
                .AsNoTracking()
                .OrderBy(tg => tg.Name)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a tax group by ID
    /// </summary>
    public async Task<TaxGroup?> GetTaxGroup(Guid taxGroupId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.TaxGroups
                .AsNoTracking()
                .FirstOrDefaultAsync(tg => tg.Id == taxGroupId, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Creates a new tax group
    /// </summary>
    public async Task<CrudResult<TaxGroup>> CreateTaxGroup(
        string name,
        decimal rate,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<TaxGroup>();

        // Validate rate
        if (rate < 0 || rate > 100)
        {
            result.AddErrorMessage("Tax rate must be between 0 and 100");
            return result;
        }

        var taxGroup = taxGroupFactory.Create(name, rate);
        taxGroup.Id = Guid.NewGuid();

        // Publish creating notification (cancelable)
        var creatingNotification = new TaxGroupCreatingNotification(taxGroup);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Tax group creation was cancelled by a notification handler");
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.TaxGroups.Add(taxGroup);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                return result.Success;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        result.ResultObject = taxGroup;
        await InvalidateTaxCacheAsync(cancellationToken);
        await notificationPublisher.PublishAsync(new TaxGroupCreatedNotification(taxGroup), cancellationToken);

        return result;
    }

    /// <summary>
    /// Updates an existing tax group by ID
    /// </summary>
    public async Task<CrudResult<TaxGroup>> UpdateTaxGroup(
        Guid taxGroupId,
        string name,
        decimal taxPercentage,
        CancellationToken cancellationToken = default)
    {
        // Validate rate
        if (taxPercentage < 0 || taxPercentage > 100)
        {
            var invalidResult = new CrudResult<TaxGroup>();
            invalidResult.AddErrorMessage("Tax rate must be between 0 and 100");
            return invalidResult;
        }
        return await UpdateTaxGroupInternalAsync(
            taxGroupId,
            name,
            taxPercentage,
            cancellationToken);
    }

    private async Task<CrudResult<TaxGroup>> UpdateTaxGroupInternalAsync(
        Guid taxGroupId,
        string? name,
        decimal taxPercentage,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<TaxGroup>();

        // Publish saving notification (cancelable), with the new values in place. No transaction is open.
        TaxGroup? proposed;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            proposed = await readScope.ExecuteWithContextAsync(db => db.TaxGroups
                .AsNoTracking()
                .FirstOrDefaultAsync(tg => tg.Id == taxGroupId, cancellationToken));
            readScope.Complete();
        }

        if (proposed == null)
        {
            result.AddErrorMessage("Tax group not found");
            return result;
        }

        proposed.Name = name;
        proposed.TaxPercentage = taxPercentage;
        var savingNotification = new TaxGroupSavingNotification(proposed);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Tax group update was cancelled by a notification handler");
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var existing = await db.TaxGroups
                    .FirstOrDefaultAsync(tg => tg.Id == taxGroupId, cancellationToken);

                if (existing == null)
                {
                    result.AddErrorMessage("Tax group not found");
                    return false;
                }

                // Includes what handlers changed
                db.Entry(existing).CurrentValues.SetValues(proposed);

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = existing;
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        // Publish saved notification (informational)
        if (result.ResultObject != null)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
            await notificationPublisher.PublishAsync(new TaxGroupSavedNotification(result.ResultObject), cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Deletes a tax group
    /// </summary>
    public async Task<CrudResult<bool>> DeleteTaxGroup(
        Guid taxGroupId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        string taxGroupName = string.Empty;

        TaxGroup? groupToDelete;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            groupToDelete = await readScope.ExecuteWithContextAsync(LoadDeletableAsync);
            readScope.Complete();
        }

        if (groupToDelete == null)
        {
            return result;
        }

        // Publish deleting notification (cancelable). No transaction is open.
        var deletingNotification = new TaxGroupDeletingNotification(groupToDelete);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, cancellationToken))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Tax group deletion was cancelled by a notification handler");
            return result;
        }

        bool deleted;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var taxGroup = await LoadDeletableAsync(db);
                if (taxGroup == null)
                {
                    return false;
                }

                // Capture name for deleted notification (before entity is removed)
                taxGroupName = taxGroup.Name ?? string.Empty;

                db.TaxGroups.Remove(taxGroup);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = true;
                return true;
            });

            if (deleted && result.Success)
            {
                scope.Complete();
            }
        }

        // Publish deleted notification (informational)
        if (deleted && result.Success)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
            await notificationPublisher.PublishAsync(new TaxGroupDeletedNotification(taxGroupId, taxGroupName), cancellationToken);
        }

        return result;

        async Task<TaxGroup?> LoadDeletableAsync(MerchelloDbContext db)
        {
            var taxGroup = await db.TaxGroups
                .FirstOrDefaultAsync(tg => tg.Id == taxGroupId, cancellationToken);

            if (taxGroup == null)
            {
                result.AddErrorMessage("Tax group not found");
                return null;
            }

            List<string> uses;
            try
            {
                uses = await GetTaxGroupUsesAsync(db, taxGroupId, cancellationToken);
            }
            catch (CryptographicException ex)
            {
                logger.LogWarning(ex, "Could not read the settings of the manual tax provider to see which tax group it uses.");
                result.AddErrorMessage(
                    "Cannot delete tax group - the settings of the manual tax provider cannot be read, and it may use this group. Save those settings again first.");
                return null;
            }

            if (uses.Count > 0)
            {
                result.AddErrorMessage($"Cannot delete tax group - it is in use by {string.Join(", ", uses)}");
                return null;
            }

            return taxGroup;
        }
    }

    /// <summary>
    /// What would have no tax any more without the group. Only the products have a foreign key that prevents that.
    /// </summary>
    [CrossStoreQuery("Tax groups are shared by all stores, so one is in use when any store uses it.")]
    private async Task<List<string>> GetTaxGroupUsesAsync(MerchelloDbContext db, Guid taxGroupId, CancellationToken cancellationToken)
    {
        List<string> uses = [];
        if (await db.RootProducts.AnyAsync(p => p.TaxGroupId == taxGroupId, cancellationToken))
        {
            uses.Add("products");
        }

        var storeNames = await db.MerchelloStores
            .Select(s => new { s.Id, s.DisplayName })
            .ToDictionaryAsync(s => s.Id, s => s.DisplayName, cancellationToken);
        var overrides = await db.ShippingTaxOverrides
            .AsNoTracking()
            .Where(o => o.ShippingTaxGroupId == taxGroupId)
            .OrderBy(o => o.CountryCode)
            .ThenBy(o => o.RegionCode)
            .ToListAsync(cancellationToken);
        uses.AddRange(overrides.Select(o =>
            $"the tax on delivery to {string.Join('-', new[] { o.CountryCode, o.RegionCode }.Where(code => !string.IsNullOrEmpty(code)))}{InStore(o.StoreId)}"));

        var manualProviders = await db.ProviderConfigurations
            .OfType<TaxProviderSetting>()
            .AsNoTracking()
            .Where(p => p.ProviderKey.ToLower() == ManualTaxProvider.Alias && p.SettingsJson != null)
            .ToListAsync(cancellationToken);
        uses.AddRange(manualProviders
            .Where(p => IsShippingTaxGroup(p.SettingsJson!, taxGroupId))
            .Select(p => $"the tax on delivery in the manual tax provider{InStore(p.StoreId)}"));

        var paymentProviders = await db.ProviderConfigurations
            .OfType<PaymentProviderSetting>()
            .AsNoTracking()
            .Where(p => p.MethodSettingsJson != null)
            .OrderBy(p => p.SortOrder)
            .ToListAsync(cancellationToken);
        uses.AddRange(paymentProviders.SelectMany(provider => provider.MethodSettings
            .Where(method => method.FeeTaxGroupId == taxGroupId)
            .Select(method => $"the payment fee of {method.DisplayNameOverride ?? method.MethodAlias}{InStore(provider.StoreId)}")));
        return uses;

        string InStore(Guid? storeId) =>
            storeId is { } id && storeNames.TryGetValue(id, out var name) ? $" (store {name})" : string.Empty;
    }

    private bool IsShippingTaxGroup(string settingsJson, Guid taxGroupId)
    {
        var json = providerSettingsProtector?.IsProtected(settingsJson) == true
            ? providerSettingsProtector.Unprotect(settingsJson)
            : settingsJson;
        return Guid.TryParse(new TaxProviderConfiguration(json).GetValue(ManualTaxProvider.ShippingTaxGroupKey), out var id) &&
               id == taxGroupId;
    }

    #region Tax Group Rates

    /// <summary>
    /// Gets the applicable tax rate for a tax group at a specific location.
    /// Lookup priority: State-specific -> Country-level -> TaxGroup default rate
    /// </summary>
    public async Task<decimal> GetApplicableRateAsync(
        Guid taxGroupId,
        string countryCode,
        string? regionCode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return 0m;

        var normalizedCountryCode = NormalizeCountryCode(countryCode);
        if (normalizedCountryCode.Length != 2 ||
            !char.IsAsciiLetter(normalizedCountryCode[0]) ||
            !char.IsAsciiLetter(normalizedCountryCode[1]))
        {
            return 0m;
        }

        var rawRegionCode = NormalizeRegionCode(regionCode);
        var normalizedRegionCode = !string.IsNullOrWhiteSpace(rawRegionCode) &&
                                   rawRegionCode.Length <= 10 &&
                                   rawRegionCode.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? rawRegionCode
            : null;
        var cacheKey = $"{Constants.CacheKeys.TaxRatePrefix}{taxGroupId}:{normalizedCountryCode}:{normalizedRegionCode ?? "_"}";
        return await cacheService.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var rate = await scope.ExecuteWithContextAsync(async db =>
                {
                    // Priority 1: State-specific rate
                    if (!string.IsNullOrWhiteSpace(normalizedRegionCode))
                    {
                        var stateRate = await db.TaxGroupRates
                            .AsNoTracking()
                            .FirstOrDefaultAsync(r =>
                                r.TaxGroupId == taxGroupId &&
                                r.CountryCode == normalizedCountryCode &&
                                r.RegionCode == normalizedRegionCode,
                                ct);

                        if (stateRate != null)
                            return stateRate.TaxPercentage;
                    }

                    // Priority 2: Country-level rate (no state specified)
                    var countryRate = await db.TaxGroupRates
                        .AsNoTracking()
                        .FirstOrDefaultAsync(r =>
                            r.TaxGroupId == taxGroupId &&
                            r.CountryCode == normalizedCountryCode &&
                            r.RegionCode == null,
                            ct);

                    if (countryRate != null)
                        return countryRate.TaxPercentage;

                    // Priority 3: Fallback to TaxGroup's default rate
                    var taxGroup = await db.TaxGroups
                        .AsNoTracking()
                        .FirstOrDefaultAsync(tg => tg.Id == taxGroupId, ct);

                    return taxGroup?.TaxPercentage ?? 0m;
                });

                scope.Complete();
                return rate;
            },
            TimeSpan.FromMinutes(5),
            [TaxCacheTag],
            cancellationToken);
    }

    /// <summary>
    /// Gets all rates for a tax group
    /// </summary>
    public async Task<List<TaxGroupRate>> GetRatesForTaxGroup(
        Guid taxGroupId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.TaxGroupRates
                .AsNoTracking()
                .Where(r => r.TaxGroupId == taxGroupId)
                .OrderBy(r => r.CountryCode)
                .ThenBy(r => r.RegionCode)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a specific tax group rate by ID
    /// </summary>
    public async Task<TaxGroupRate?> GetTaxGroupRate(
        Guid rateId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.TaxGroupRates
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == rateId, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Creates a new geographic tax rate
    /// </summary>
    public async Task<CrudResult<TaxGroupRate>> CreateTaxGroupRate(
        Guid taxGroupId,
        string countryCode,
        string? regionCode,
        decimal taxPercentage,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<TaxGroupRate>();

        // Validate rate
        if (taxPercentage < 0 || taxPercentage > 100)
        {
            result.AddErrorMessage("Tax rate must be between 0 and 100");
            return result;
        }

        if (string.IsNullOrWhiteSpace(countryCode))
        {
            result.AddErrorMessage("Country code is required");
            return result;
        }

        var normalizedCountryCode = NormalizeCountryCode(countryCode);
        var normalizedState = NormalizeRegionCode(regionCode);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                // Check if tax group exists
                var taxGroupExists = await db.TaxGroups
                    .AnyAsync(tg => tg.Id == taxGroupId, cancellationToken);

                if (!taxGroupExists)
                {
                    result.AddErrorMessage("Tax group not found");
                    return false;
                }

                // Check for duplicate rate
                var duplicateExists = await db.TaxGroupRates
                    .AnyAsync(r =>
                        r.TaxGroupId == taxGroupId &&
                        r.CountryCode == normalizedCountryCode &&
                        r.RegionCode == normalizedState,
                        cancellationToken);

                if (duplicateExists)
                {
                    result.AddErrorMessage("A rate for this location already exists");
                    return false;
                }

                var rate = new TaxGroupRate
                {
                    TaxGroupId = taxGroupId,
                    CountryCode = normalizedCountryCode,
                    RegionCode = normalizedState,
                    TaxPercentage = taxPercentage
                };

                db.TaxGroupRates.Add(rate);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                result.ResultObject = rate;
                return true;
            });
            scope.Complete();
        }

        if (result.Success)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Updates an existing geographic tax rate
    /// </summary>
    public async Task<CrudResult<TaxGroupRate>> UpdateTaxGroupRate(
        Guid rateId,
        decimal taxPercentage,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<TaxGroupRate>();

        // Validate rate
        if (taxPercentage < 0 || taxPercentage > 100)
        {
            result.AddErrorMessage("Tax rate must be between 0 and 100");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var existing = await db.TaxGroupRates
                    .FirstOrDefaultAsync(r => r.Id == rateId, cancellationToken);

                if (existing == null)
                {
                    result.AddErrorMessage("Tax rate not found");
                    return false;
                }

                existing.TaxPercentage = taxPercentage;
                existing.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                result.ResultObject = existing;
                return true;
            });
            scope.Complete();
        }

        if (result.Success)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Deletes a geographic tax rate
    /// </summary>
    public async Task<CrudResult<bool>> DeleteTaxGroupRate(
        Guid rateId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var rate = await db.TaxGroupRates
                    .FirstOrDefaultAsync(r => r.Id == rateId, cancellationToken);

                if (rate == null)
                {
                    result.AddErrorMessage("Tax rate not found");
                    return false;
                }

                db.TaxGroupRates.Remove(rate);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                result.ResultObject = true;
                return true;
            });
            scope.Complete();
        }

        if (result.Success)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
        }

        return result;
    }

    #endregion

    #region Shipping Tax Overrides

    /// <summary>
    /// Gets a shipping tax override for a specific location.
    /// Lookup priority: State-specific -> Country-level -> null (no override)
    /// </summary>
    public async Task<ShippingTaxOverride?> GetShippingTaxOverrideAsync(
        string countryCode,
        string? regionCode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return null;

        var normalizedCountryCode = NormalizeCountryCode(countryCode);
        var normalizedRegionCode = NormalizeRegionCode(regionCode);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Priority 1: State-specific override
            if (!string.IsNullOrWhiteSpace(normalizedRegionCode))
            {
                var stateOverride = await db.ShippingTaxOverrides
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .Include(o => o.ShippingTaxGroup)
                    .FirstOrDefaultAsync(o =>
                        o.CountryCode == normalizedCountryCode &&
                        o.RegionCode == normalizedRegionCode,
                        cancellationToken);

                if (stateOverride != null)
                    return stateOverride;
            }

            // Priority 2: Country-level override
            var countryOverride = await db.ShippingTaxOverrides
                .AsNoTracking()
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Include(o => o.ShippingTaxGroup)
                .FirstOrDefaultAsync(o =>
                    o.CountryCode == normalizedCountryCode &&
                    o.RegionCode == null,
                    cancellationToken);

            return countryOverride;
        });

        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a shipping tax override by ID
    /// </summary>
    public async Task<ShippingTaxOverride?> GetShippingTaxOverrideByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ShippingTaxOverrides
                .AsNoTracking()
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Include(o => o.ShippingTaxGroup)
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets all shipping tax overrides
    /// </summary>
    public async Task<List<ShippingTaxOverride>> GetAllShippingTaxOverridesAsync(
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ShippingTaxOverrides
                .AsNoTracking()
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Include(o => o.ShippingTaxGroup)
                .OrderBy(o => o.CountryCode)
                .ThenBy(o => o.RegionCode)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Creates a new shipping tax override
    /// </summary>
    public async Task<CrudResult<ShippingTaxOverride>> CreateShippingTaxOverrideAsync(
        CreateShippingTaxOverrideDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ShippingTaxOverride>();

        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.AddErrorMessage("Country code is required");
            return result;
        }

        var normalizedCountryCode = NormalizeCountryCode(dto.CountryCode);
        var normalizedState = NormalizeRegionCode(dto.RegionCode);

        var entity = new ShippingTaxOverride
        {
            StoreId = storeContext?.GetStampStoreId(),
            CountryCode = normalizedCountryCode,
            RegionCode = normalizedState,
            ShippingTaxGroupId = dto.ShippingTaxGroupId
        };

        // Publish creating notification (cancelable)
        var creatingNotification = new ShippingTaxOverrideCreatingNotification(entity);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Shipping tax override creation was cancelled by a notification handler");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                // Check for duplicate within active store scope
                var duplicateExists = await db.ShippingTaxOverrides
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .AnyAsync(o =>
                        o.CountryCode == entity.CountryCode &&
                        o.RegionCode == normalizedState,
                        cancellationToken);

                if (duplicateExists)
                {
                    result.AddErrorMessage("A shipping tax override for this location already exists");
                    return false;
                }

                // Validate tax group exists if specified
                if (entity.ShippingTaxGroupId.HasValue)
                {
                    var taxGroupExists = await db.TaxGroups
                        .AnyAsync(tg => tg.Id == entity.ShippingTaxGroupId.Value, cancellationToken);

                    if (!taxGroupExists)
                    {
                        result.AddErrorMessage("Tax group not found");
                        return false;
                    }
                }

                db.ShippingTaxOverrides.Add(entity);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                result.ResultObject = entity;
                return true;
            });
            scope.Complete();
        }

        // Publish created notification (informational)
        if (result.Success)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
            await notificationPublisher.PublishAsync(
                new ShippingTaxOverrideCreatedNotification(entity), cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Updates an existing shipping tax override
    /// </summary>
    public async Task<CrudResult<ShippingTaxOverride>> UpdateShippingTaxOverrideAsync(
        Guid id,
        UpdateShippingTaxOverrideDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ShippingTaxOverride>();

        ShippingTaxOverride? proposed;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            proposed = await readScope.ExecuteWithContextAsync(LoadUpdatableAsync);
            readScope.Complete();
        }

        if (proposed == null)
        {
            return result;
        }

        // Publish saving notification (cancelable), with the new values in place. No transaction is open.
        proposed.ShippingTaxGroupId = dto.ShippingTaxGroupId;
        proposed.DateUpdated = DateTime.UtcNow;
        var savingNotification = new ShippingTaxOverrideSavingNotification(proposed);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Shipping tax override update was cancelled by a notification handler");
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var existing = await LoadUpdatableAsync(db);
                if (existing == null)
                {
                    return false;
                }

                // Includes what handlers changed
                db.Entry(existing).CurrentValues.SetValues(proposed);

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = existing;
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        // Publish saved notification (informational)
        if (result.ResultObject != null)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
            await notificationPublisher.PublishAsync(
                new ShippingTaxOverrideSavedNotification(result.ResultObject), cancellationToken);
        }

        return result;

        async Task<ShippingTaxOverride?> LoadUpdatableAsync(MerchelloDbContext db)
        {
            var existing = await db.ShippingTaxOverrides
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

            if (existing == null)
            {
                result.AddErrorMessage("Shipping tax override not found");
                return null;
            }

            // Validate tax group exists if specified
            if (dto.ShippingTaxGroupId.HasValue)
            {
                var taxGroupExists = await db.TaxGroups
                    .AnyAsync(tg => tg.Id == dto.ShippingTaxGroupId.Value, cancellationToken);

                if (!taxGroupExists)
                {
                    result.AddErrorMessage("Tax group not found");
                    return null;
                }
            }

            return existing;
        }
    }

    /// <summary>
    /// Deletes a shipping tax override
    /// </summary>
    public async Task<CrudResult<bool>> DeleteShippingTaxOverrideAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        string countryCode = string.Empty;
        string? regionCode = null;

        ShippingTaxOverride? overrideToDelete;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            overrideToDelete = await readScope.ExecuteWithContextAsync(db => db.ShippingTaxOverrides
                .AsNoTracking()
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .FirstOrDefaultAsync(o => o.Id == id, cancellationToken));
            readScope.Complete();
        }

        if (overrideToDelete == null)
        {
            result.AddErrorMessage("Shipping tax override not found");
            return result;
        }

        // Publish deleting notification (cancelable). No transaction is open.
        var deletingNotification = new ShippingTaxOverrideDeletingNotification(overrideToDelete);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, cancellationToken))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Shipping tax override deletion was cancelled by a notification handler");
            return result;
        }

        bool deleted;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var entity = await db.ShippingTaxOverrides
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

                if (entity == null)
                {
                    result.AddErrorMessage("Shipping tax override not found");
                    return false;
                }

                // Capture details for deleted notification
                countryCode = entity.CountryCode;
                regionCode = entity.RegionCode;

                db.ShippingTaxOverrides.Remove(entity);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = true;
                return true;
            });

            if (deleted && result.Success)
            {
                scope.Complete();
            }
        }

        // Publish deleted notification (informational)
        if (deleted && result.Success)
        {
            await InvalidateTaxCacheAsync(cancellationToken);
            await notificationPublisher.PublishAsync(
                new ShippingTaxOverrideDeletedNotification(id, countryCode, regionCode),
                cancellationToken);
        }

        return result;
    }

    #endregion

    private static string NormalizeCountryCode(string countryCode) => countryCode.Trim().ToUpperInvariant();

    private static string? NormalizeRegionCode(string? regionCode) =>
        string.IsNullOrWhiteSpace(regionCode) ? null : regionCode.Trim().ToUpperInvariant();

    private Task InvalidateTaxCacheAsync(CancellationToken cancellationToken) =>
        cacheService.RemoveByTagAsync(TaxCacheTag, cancellationToken);
}
