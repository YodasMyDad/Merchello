using System.Collections.Concurrent;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Providers;

/// <summary>
/// Discovers and configures fulfilment provider implementations.
/// </summary>
public class FulfilmentProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IOptions<FulfilmentSettings> settings,
    ILogger<FulfilmentProviderManager> logger,
    IProviderSettingsProtector? providerSettingsProtector = null,
    IStoreContext? storeContext = null,
    IFulfilmentRetryTrigger? retryTrigger = null) : IFulfilmentProviderManager, IDisposable
{
    private static readonly TimeSpan RetiredSlotGracePeriod = TimeSpan.FromMinutes(1);
    private readonly FulfilmentSettings _settings = settings.Value;
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ProviderStoreScopeHelper.CacheSlot<RegisteredFulfilmentProvider>> _storeCaches = new();
    private readonly ConcurrentQueue<(ProviderStoreScopeHelper.CacheSlot<RegisteredFulfilmentProvider> Slot, DateTime RetiredAtUtc)> _retiredSlots = new();
    private long _cacheVersion;
    private int _disposed;

    public async Task<IReadOnlyCollection<RegisteredFulfilmentProvider>> GetProvidersAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var cacheKey = ProviderStoreScopeHelper.ResolveCacheKey(storeContext);
        if (_storeCaches.TryGetValue(cacheKey, out var cachedSlot))
        {
            return cachedSlot.Providers;
        }

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_storeCaches.TryGetValue(cacheKey, out cachedSlot))
            {
                return cachedSlot.Providers;
            }

            DrainExpiredRetiredSlots();
            var versionBeforeLoad = Volatile.Read(ref _cacheVersion);
            var newScope = serviceScopeFactory.CreateScope();
            List<RegisteredFulfilmentProvider> registeredProviders = [];
            try
            {
                List<FulfilmentProviderConfiguration> configurations;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    configurations = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<FulfilmentProviderConfiguration>()
                            .AsNoTracking()
                            .Where(c => c.StoreId == null || (cacheKey != Guid.Empty && c.StoreId == cacheKey))
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                }

                var providerInstances = extensionManager.GetInstances<IFulfilmentProvider>(
                        predicate: null,
                        useCaching: cacheKey == Guid.Empty,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<IFulfilmentProvider>()
                    .ToList();

                HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);

                foreach (var provider in providerInstances)
                {
                    var metadata = provider.Metadata;
                    if (string.IsNullOrWhiteSpace(metadata.Key))
                    {
                        logger.LogWarning("Fulfilment provider {ProviderType} has an empty metadata key and will be ignored.", provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Key);
                        continue;
                    }

                    if (!keys.Add(metadata.Key))
                    {
                        logger.LogWarning("Duplicate fulfilment provider key '{ProviderKey}' detected. Provider {ProviderType} will be skipped.", metadata.Key, provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Key);
                        continue;
                    }

                    if (!IsFeatureEnabled(metadata.Key))
                    {
                        logger.LogDebug(
                            "Skipping fulfilment provider {ProviderKey} because its feature flag is disabled.",
                            metadata.Key);
                        DisposeProvider(provider, metadata.Key);
                        continue;
                    }

                    var (configuration, settingsSource) = await ProviderCredentialResolver.ResolveAsync(
                        configurations,
                        metadata.Key,
                        cacheKey,
                        provider.GetConfigurationFieldsAsync,
                        json => UnprotectSettingsJson(json)!,
                        followsGlobalSwitch: true,
                        cancellationToken,
                        isBuiltIn: ProviderCredentialResolver.IsBuiltIn(provider));
                    if (configuration is { StoreId: not null })
                    {
                        configuration.SharedConfigurationId = configurations.Find(c =>
                            c.StoreId == null &&
                            string.Equals(c.ProviderKey, metadata.Key, StringComparison.OrdinalIgnoreCase))?.Id;
                    }

                    try
                    {
                        if (configuration != null && !string.IsNullOrWhiteSpace(configuration.SettingsJson))
                        {
                            configuration.SettingsJson = UnprotectSettingsJson(configuration.SettingsJson);
                        }

                        if (configuration == settingsSource)
                        {
                            await provider.ConfigureAsync(configuration, cancellationToken);
                        }
                        else
                        {
                            // Only the store's own provider instance sees the global secrets, never the registered row.
                            var globalSettingsJson = UnprotectSettingsJson(settingsSource?.SettingsJson);
                            configuration!.GlobalSettingsWithoutSecretsJson = JsonSerializer.Serialize(
                                await ProviderCredentialResolver.WithoutSecretsAsync(
                                    ProviderSettingsMaskingHelper.ParseSettingsAsStrings(globalSettingsJson),
                                    provider.GetConfigurationFieldsAsync,
                                    cancellationToken));
                            await provider.ConfigureAsync(new FulfilmentProviderConfiguration
                            {
                                Id = configuration.Id,
                                StoreId = configuration.StoreId,
                                ProviderKey = configuration.ProviderKey,
                                DisplayName = configuration.DisplayName,
                                IsEnabled = configuration.IsEnabled,
                                InventorySyncMode = configuration.InventorySyncMode,
                                SettingsJson = globalSettingsJson,
                                SortOrder = configuration.SortOrder,
                                CreateDate = configuration.CreateDate,
                                UpdateDate = configuration.UpdateDate,
                                UsesGlobalConfiguration = true
                            }, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to configure fulfilment provider {ProviderKey}. Provider will be skipped.", metadata.Key);
                        DisposeProvider(provider, metadata.Key);
                        continue;
                    }

                    registeredProviders.Add(new RegisteredFulfilmentProvider(provider, configuration));
                }

                var newSlot = new ProviderStoreScopeHelper.CacheSlot<RegisteredFulfilmentProvider>(registeredProviders, newScope);
                if (Volatile.Read(ref _cacheVersion) == versionBeforeLoad)
                {
                    if (_storeCaches.TryGetValue(cacheKey, out var previousSlot))
                    {
                        RetireSlot(previousSlot);
                    }

                    _storeCaches[cacheKey] = newSlot;
                }
                else
                {
                    RetireSlot(newSlot);
                }

                return registeredProviders;
            }
            catch
            {
                DisposeProviderList(registeredProviders);
                newScope.Dispose();
                throw;
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<IReadOnlyCollection<RegisteredFulfilmentProvider>> GetEnabledProvidersAsync(CancellationToken cancellationToken = default)
    {
        var providers = await GetProvidersAsync(cancellationToken);
        return providers
            .Where(p => p.IsEnabled)
            .OrderBy(p => p.SortOrder)
            .ToList();
    }

    public async Task<RegisteredFulfilmentProvider?> GetProviderAsync(string providerKey, bool requireEnabled = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerKey))
        {
            return null;
        }

        var providers = await GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Key, providerKey, StringComparison.OrdinalIgnoreCase));

        if (provider == null)
        {
            return null;
        }

        if (requireEnabled && !provider.IsEnabled)
        {
            return null;
        }

        return provider;
    }

    public async Task<RegisteredFulfilmentProvider?> GetConfiguredProviderAsync(Guid configurationId, CancellationToken cancellationToken = default)
    {
        var providers = await GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p => p.Configuration?.Id == configurationId);
        if (provider != null || !providers.Any(p => p.Configuration is { StoreId: not null, UsesGlobalConfiguration: true }))
        {
            return provider;
        }

        // An order sent before the store had its own row points at the global row. A store row that uses the global
        // credentials is the same 3PL account, so it can still cancel or update that order.
        using var scope = efCoreScopeProvider.CreateScope();
        var globalKey = await scope.ExecuteWithContextAsync(async db =>
            await db.ProviderConfigurations
                .OfType<FulfilmentProviderConfiguration>()
                .Where(c => c.Id == configurationId && c.StoreId == null)
                .Select(c => c.ProviderKey)
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();

        return globalKey == null
            ? null
            : providers.FirstOrDefault(p =>
                p.Configuration is { UsesGlobalConfiguration: true } &&
                string.Equals(p.Metadata.Key, globalKey, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<FulfilmentProviderConfiguration> SaveConfigurationAsync(FulfilmentProviderConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var normalizedKey = configuration.ProviderKey.Trim().ToLowerInvariant();
        // A row that was loaded in a store with the global settings must not carry them into the store's own row.
        var plaintextSettings = configuration.UsesGlobalConfiguration
            ? null
            : UnprotectSettingsJson(configuration.SettingsJson);
        var keepsStoredSettings = configuration.HasUnreadableConfiguration && string.IsNullOrWhiteSpace(plaintextSettings);

        var ambientTargetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var targetStoreId = ambientTargetStoreId ?? configuration.StoreId;
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);
        var metadata = (await GetProviderAsync(normalizedKey, requireEnabled: false, cancellationToken))?.Metadata;

        void ApplySettings(FulfilmentProviderConfiguration row, bool isNewRow)
        {
            if (!isNewRow && configuration.KeepsSettingsInUse)
            {
                return;
            }

            if (configuration.UsesGlobalConfiguration)
            {
                rowWriter.UseGlobal(row);
            }
            else if (!keepsStoredSettings)
            {
                rowWriter.SetSettings(row, plaintextSettings, isNewRow);
            }
        }

        async Task<(FulfilmentProviderConfiguration Saved, bool BecameEnabled)> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();

            var saved = await ProviderRowWriter.WriteAsync(scope, async db =>
            {
                var allConfigs = await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .Where(c => c.StoreId == targetStoreId)
                    .ToListAsync(cancellationToken);

                var isGlobalEnabled = await ProviderRowWriter.GetGlobalSwitchAsync<FulfilmentProviderConfiguration>(
                    db, targetStoreId, normalizedKey, cancellationToken);
                var existing = allConfigs.FirstOrDefault(c => c.Id == configuration.Id)
                    ?? allConfigs.FirstOrDefault(c =>
                        string.Equals(c.ProviderKey, normalizedKey, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    var wasEnabled = existing.IsEnabled;
                    existing.DisplayName = configuration.DisplayName;
                    existing.IsEnabled = configuration.IsEnabled;
                    existing.InventorySyncMode = configuration.InventorySyncMode;
                    existing.SortOrder = configuration.SortOrder;
                    existing.UpdateDate = DateTime.UtcNow;
                    var hadOwnAccount = rowWriter.HasOwnAccount(existing);
                    var settingsBefore = existing.SettingsJson;
                    ApplySettings(existing, isNewRow: false);
                    var isOtherAccount = IsOtherAccount(settingsBefore, existing.SettingsJson, metadata);
                    if (!existing.StoreId.HasValue && isOtherAccount)
                    {
                        await EnsureGlobalAccountHoldsNoOpenOrdersAsync(db, existing, rowWriter, cancellationToken);
                    }
                    else if (existing.StoreId.HasValue &&
                             (hadOwnAccount != rowWriter.HasOwnAccount(existing) || (hadOwnAccount && isOtherAccount)))
                    {
                        await EnsureAccountHoldsNoOpenOrdersAsync(db, existing, hadOwnAccount, cancellationToken);
                    }

                    rowWriter.SetEnabled(existing, configuration.IsEnabled, isGlobalEnabled);
                    await ProviderRowWriter.SaveAsync(db, cancellationToken);
                    return (existing, !wasEnabled && existing.IsEnabled);
                }

                var entityToAdd = new FulfilmentProviderConfiguration
                {
                    Id = targetStoreId.HasValue ? Shared.Extensions.GuidExtensions.NewSequentialGuid : configuration.Id,
                    StoreId = targetStoreId,
                    ProviderKey = normalizedKey,
                    DisplayName = configuration.DisplayName,
                    IsEnabled = configuration.IsEnabled,
                    InventorySyncMode = configuration.InventorySyncMode,
                    SortOrder = configuration.SortOrder,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                };
                ApplySettings(entityToAdd, isNewRow: true);
                if (entityToAdd.StoreId.HasValue && rowWriter.HasOwnAccount(entityToAdd))
                {
                    await EnsureAccountHoldsNoOpenOrdersAsync(db, entityToAdd, isOwnAccount: false, cancellationToken);
                }

                rowWriter.SetEnabled(entityToAdd, configuration.IsEnabled, isGlobalEnabled);
                db.ProviderConfigurations.Add(entityToAdd);
                await ProviderRowWriter.SaveAsync(db, cancellationToken);
                return (entityToAdd, entityToAdd.IsEnabled);
            });

            scope.Complete();
            return saved;
        }

        FulfilmentProviderConfiguration result;
        bool becameEnabled;
        try
        {
            (result, becameEnabled) = await PersistAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Concurrent write detected when saving fulfilment provider '{ProviderKey}'. Retrying as update.", normalizedKey);
            (result, becameEnabled) = await PersistAsync();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);
        if (becameEnabled)
        {
            retryTrigger?.SignalProviderEnabled();
        }

        return new FulfilmentProviderConfiguration
        {
            Id = result.Id,
            StoreId = result.StoreId,
            ProviderKey = result.ProviderKey,
            DisplayName = result.DisplayName,
            IsEnabled = result.IsEnabled,
            InventorySyncMode = result.InventorySyncMode,
            SettingsJson = plaintextSettings,
            SortOrder = result.SortOrder,
            CreateDate = result.CreateDate,
            UpdateDate = result.UpdateDate
        };
    }

    public async Task<bool> SetProviderEnabledAsync(Guid configurationId, bool enabled, CancellationToken cancellationToken = default)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);
        bool success;
        bool becameEnabled;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (success, becameEnabled) = await ProviderRowWriter.WriteAsync(scope, async db =>
            {
                var config = await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .FirstOrDefaultAsync(c => c.Id == configurationId, cancellationToken);

                if (config == null ||
                    (config.StoreId.HasValue && config.StoreId != targetStoreId))
                {
                    return (false, false);
                }

                bool wasEnabled;
                bool isNowEnabled;
                if (targetStoreId.HasValue && !config.StoreId.HasValue)
                {
                    var existingOverride = await db.ProviderConfigurations
                        .OfType<FulfilmentProviderConfiguration>()
                        .FirstOrDefaultAsync(
                            c => c.StoreId == targetStoreId && c.ProviderKey == config.ProviderKey,
                            cancellationToken);
                    wasEnabled = existingOverride?.IsEnabled ?? config.IsEnabled;
                    if (existingOverride == null)
                    {
                        existingOverride = new FulfilmentProviderConfiguration
                        {
                            Id = Shared.Extensions.GuidExtensions.NewSequentialGuid,
                            StoreId = targetStoreId,
                            ProviderKey = config.ProviderKey,
                            DisplayName = config.DisplayName,
                            IsEnabled = enabled,
                            InventorySyncMode = config.InventorySyncMode,
                            SortOrder = config.SortOrder,
                            CreateDate = DateTime.UtcNow
                        };
                        rowWriter.UseGlobal(existingOverride);
                        db.ProviderConfigurations.Add(existingOverride);
                    }

                    rowWriter.SetEnabled(existingOverride, enabled, config.IsEnabled);
                    existingOverride.UpdateDate = DateTime.UtcNow;
                    isNowEnabled = existingOverride.IsEnabled;
                }
                else
                {
                    wasEnabled = config.IsEnabled;
                    var isGlobalEnabled = await ProviderRowWriter.GetGlobalSwitchAsync<FulfilmentProviderConfiguration>(
                        db, config.StoreId, config.ProviderKey, cancellationToken);
                    rowWriter.SetEnabled(config, enabled, isGlobalEnabled);
                    config.UpdateDate = DateTime.UtcNow;
                    isNowEnabled = config.IsEnabled;
                }

                await ProviderRowWriter.SaveAsync(db, cancellationToken);
                return (true, !wasEnabled && isNowEnabled);
            });

            scope.Complete();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);
        if (becameEnabled)
        {
            retryTrigger?.SignalProviderEnabled();
        }

        return success;
    }

    public async Task UpdateSortOrderAsync(IEnumerable<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);
        var idList = orderedIds.Distinct().ToList();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await ProviderRowWriter.WriteAsync<bool>(scope, async db =>
            {
                var matchingConfigs = await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .Where(c => idList.Contains(c.Id) &&
                                (c.StoreId == targetStoreId || (targetStoreId.HasValue && c.StoreId == null)))
                    .ToListAsync(cancellationToken);

                Dictionary<string, FulfilmentProviderConfiguration> existingStoreOverridesByKey = new(StringComparer.OrdinalIgnoreCase);
                if (targetStoreId.HasValue)
                {
                    var storeOverrides = await db.ProviderConfigurations
                        .OfType<FulfilmentProviderConfiguration>()
                        .Where(c => c.StoreId == targetStoreId)
                        .ToListAsync(cancellationToken);
                    foreach (var ov in storeOverrides)
                    {
                        existingStoreOverridesByKey[ov.ProviderKey] = ov;
                    }
                }

                var now = DateTime.UtcNow;
                for (var i = 0; i < idList.Count; i++)
                {
                    var config = matchingConfigs.FirstOrDefault(c => c.Id == idList[i]);
                    if (config == null)
                    {
                        continue;
                    }

                    if (targetStoreId.HasValue && !config.StoreId.HasValue)
                    {
                        if (existingStoreOverridesByKey.TryGetValue(config.ProviderKey, out var existingOverride))
                        {
                            existingOverride.SortOrder = i;
                            existingOverride.UpdateDate = now;
                        }
                        else
                        {
                            var createdOverride = new FulfilmentProviderConfiguration
                            {
                                Id = Shared.Extensions.GuidExtensions.NewSequentialGuid,
                                StoreId = targetStoreId,
                                ProviderKey = config.ProviderKey,
                                DisplayName = config.DisplayName,
                                IsEnabled = rowWriter.IsNewRowEnabled(config),
                                InventorySyncMode = config.InventorySyncMode,
                                SortOrder = i,
                                CreateDate = now,
                                UpdateDate = now
                            };
                            rowWriter.UseGlobal(createdOverride);
                            db.ProviderConfigurations.Add(createdOverride);
                            existingStoreOverridesByKey[config.ProviderKey] = createdOverride;
                        }
                    }
                    else
                    {
                        config.SortOrder = i;
                        config.UpdateDate = now;
                    }
                }

                await ProviderRowWriter.SaveAsync(db, cancellationToken);
                return true;
            });

            scope.Complete();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);
    }

    public async Task<bool> DeleteConfigurationAsync(Guid configurationId, CancellationToken cancellationToken = default)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);
        var registered = await GetConfiguredProviderAsync(configurationId, cancellationToken);
        var metadata = registered?.Metadata;
        var needsCredentials = registered == null ||
            await ProviderCredentialResolver.TryGetFieldsAsync(registered.Provider.GetConfigurationFieldsAsync, cancellationToken) is not { } fields ||
            ProviderCredentialResolver.NeedsCredentials(fields);
        bool success;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var config = await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .FirstOrDefaultAsync(c => c.Id == configurationId && c.StoreId == targetStoreId, cancellationToken);

                if (config == null)
                {
                    return false;
                }

                if (config.StoreId.HasValue && rowWriter.HasOwnAccount(config))
                {
                    await EnsureAccountHoldsNoOpenOrdersAsync(db, config, isOwnAccount: true, cancellationToken);
                }
                else if (config.StoreId.HasValue)
                {
                    await PointOrdersAtGlobalRowAsync(db, config, cancellationToken);
                }
                else if (metadata is { SupportsOrderCancellation: true } or { SupportsWebhooks: true } or { SupportsPolling: true })
                {
                    // At a provider without any of these, Merchello can neither cancel nor track an order anyway.
                    await EnsureGlobalAccountHoldsNoOpenOrdersAsync(db, config, rowWriter, cancellationToken);
                }
                else
                {
                    await StopUnfinishedOrdersAsync(db, config, cancellationToken);
                }

                await MoveLinksAsync(db, config, row => !needsCredentials || rowWriter.HasOwnAccount(row), cancellationToken);
                db.ProviderConfigurations.Remove(config);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            scope.Complete();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);
        return success;
    }

    /// <summary>
    /// Refuses a change of the 3PL account while the store has open orders at the current one. An order that the account
    /// certainly refused is not there. One of a deleted invoice only counts while the 3PL reports a parcel for it that is
    /// not on its way yet: nobody can open such an order in the backoffice any more.
    /// </summary>
    /// <param name="isOwnAccount">
    /// Whether the current account is the store's own. The global account also holds the orders that the store sent before
    /// it had a row.
    /// </param>
    private static async Task EnsureAccountHoldsNoOpenOrdersAsync(
        MerchelloDbContext db,
        FulfilmentProviderConfiguration storeRow,
        bool isOwnAccount,
        CancellationToken cancellationToken)
    {
        var providerKey = storeRow.ProviderKey.ToLowerInvariant();
        var globalIds = db.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .Where(c => c.StoreId == null && c.ProviderKey.ToLower() == providerKey)
            .Select(c => (Guid?)c.Id);
        await EnsureNoOpenOrdersAsync(
            db,
            db.Orders.Where(o => o.FulfilmentProviderConfigurationId == storeRow.Id ||
                                 (!isOwnAccount && o.StoreId == storeRow.StoreId && globalIds.Contains(o.FulfilmentProviderConfigurationId))),
            isGlobalAccount: false,
            cancellationToken);
    }

    /// <summary>
    /// The same for the global account, which also holds the orders of every store that uses the global settings.
    /// </summary>
    private static async Task EnsureGlobalAccountHoldsNoOpenOrdersAsync(
        MerchelloDbContext db,
        FulfilmentProviderConfiguration globalRow,
        ProviderRowWriter rowWriter,
        CancellationToken cancellationToken)
    {
        var providerKey = globalRow.ProviderKey.ToLowerInvariant();
        var rowIds = (await db.ProviderConfigurations
                .OfType<FulfilmentProviderConfiguration>()
                .AsNoTracking()
                .Where(c => c.StoreId != null && c.ProviderKey.ToLower() == providerKey)
                .ToListAsync(cancellationToken))
            .Where(row => !rowWriter.HasOwnAccount(row))
            .Select(row => (Guid?)row.Id)
            .Append(globalRow.Id)
            .ToList();
        await EnsureNoOpenOrdersAsync(
            db,
            db.Orders.Where(o => rowIds.Contains(o.FulfilmentProviderConfigurationId)),
            isGlobalAccount: true,
            cancellationToken);
    }

    private static async Task EnsureNoOpenOrdersAsync(
        MerchelloDbContext db,
        IQueryable<Order> ordersAtAccount,
        bool isGlobalAccount,
        CancellationToken cancellationToken)
    {
        var openOrders = ordersAtAccount
            .AsNoTracking()
            .Where(o => o.Status != OrderStatus.Shipped &&
                        o.Status != OrderStatus.Completed &&
                        o.Status != OrderStatus.Cancelled);
        var visibleOrders = openOrders.Where(o => !db.Invoices.Any(i => i.Id == o.InvoiceId && i.IsDeleted));

        // A send without an error is still running or was interrupted.
        if (await visibleOrders.AnyAsync(
                o => (o.FulfilmentProviderReference != null && o.FulfilmentProviderReference != "") ||
                     o.FulfilmentErrorMessage == null ||
                     o.FulfilmentErrorMessage == "",
                cancellationToken))
        {
            throw new FulfilmentAccountInUseException(isGlobalAccount);
        }

        var failedOrders = await visibleOrders
            .Select(o => new { o.FulfilmentErrorMessage, o.FulfilmentRetryCount, o.ExtendedData })
            .ToListAsync(cancellationToken);
        if (failedOrders.Any(o => !FulfilmentRefusal.IsCertain(o.FulfilmentErrorMessage, o.FulfilmentRetryCount, o.ExtendedData)))
        {
            throw new FulfilmentAccountInUseException(isGlobalAccount);
        }

        // Only these statuses still follow the provider's updates, so only these can be finished there.
        var deletedOrders = (await openOrders
            .Where(o => (o.Status == OrderStatus.Processing ||
                         o.Status == OrderStatus.OnHold ||
                         o.Status == OrderStatus.PartiallyShipped) &&
                        o.FulfilmentProviderReference != null &&
                        o.FulfilmentProviderReference != "" &&
                        db.Invoices.Any(i => i.Id == o.InvoiceId && i.IsDeleted) &&
                        db.Shipments.Any(s => s.OrderId == o.Id &&
                                              s.ProviderShipmentId != null &&
                                              (s.Status == ShipmentStatus.Preparing || s.Status == ShipmentStatus.Cancelled)))
            .OrderBy(o => o.DateCreated)
            .Select(o => new
            {
                o.Status,
                Reference = o.FulfilmentProviderReference!,
                InvoiceDeleted = db.Invoices.Where(i => i.Id == o.InvoiceId).Select(i => i.DateDeleted).FirstOrDefault(),
                Parcels = db.Shipments
                    .Where(s => s.OrderId == o.Id && s.ProviderShipmentId != null)
                    .Select(s => new { s.Status, s.DateCreated, s.ExtendedData })
                    .ToList()
            })
            .ToListAsync(cancellationToken))
            .Where(o =>
            {
                // Deleting an invoice cancels waiting parcels in Merchello only, but not those of an order that was partly
                // sent by then. A cancelled parcel of such an order was cancelled before, so nothing waits any more.
                var wasPartlySent = o.Status == OrderStatus.PartiallyShipped && o.Parcels.Any(p =>
                    p.Status is ShipmentStatus.Shipped or ShipmentStatus.Delivered && p.DateCreated <= o.InvoiceDeleted);
                return o.Parcels.Any(p =>
                    p.Status == ShipmentStatus.Preparing ||
                    (p.Status == ShipmentStatus.Cancelled && !wasPartlySent && !OrderParcels.IsCancelledByProvider(p.ExtendedData)));
            })
            .Select(o => o.Reference)
            .Take(5)
            .ToList();
        if (deletedOrders.Count > 0)
        {
            throw new FulfilmentAccountInUseException(deletedOrders);
        }
    }

    /// <summary>
    /// Whether a setting that names the account got another value. A new token for the same account does not count.
    /// </summary>
    private bool IsOtherAccount(string? settingsBefore, string? settingsAfter, FulfilmentProviderMetadata? metadata)
    {
        if (metadata is not { AccountSettingKeys.Count: > 0 } || settingsBefore == settingsAfter)
        {
            return false;
        }

        var before = ReadSettings(settingsBefore);
        var after = ReadSettings(settingsAfter);
        return metadata.AccountSettingKeys.Any(key =>
            before.GetValueOrDefault(key)?.ToString()?.Trim() is { Length: > 0 } value &&
            value != after.GetValueOrDefault(key)?.ToString()?.Trim());
    }

    /// <summary>
    /// Settings that cannot be read are empty: whoever enters them again must not be stopped.
    /// </summary>
    private Dictionary<string, object?> ReadSettings(string? settingsJson)
    {
        try
        {
            return UnprotectSettingsJson(settingsJson) is { Length: > 0 } json
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(json) ?? []
                : [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// An order whose submission is running or was interrupted is only known by the configuration that it names, and it
    /// loses that now. It must not be sent somewhere else before somebody has asked this provider.
    /// </summary>
    private static async Task StopUnfinishedOrdersAsync(
        MerchelloDbContext db,
        FulfilmentProviderConfiguration config,
        CancellationToken cancellationToken)
    {
        var orders = await db.Orders
            .Where(o => o.FulfilmentProviderConfigurationId == config.Id &&
                        o.Status != OrderStatus.Shipped &&
                        o.Status != OrderStatus.Completed &&
                        o.Status != OrderStatus.Cancelled &&
                        (o.FulfilmentProviderReference == null || o.FulfilmentProviderReference == "") &&
                        (o.FulfilmentErrorMessage == null || o.FulfilmentErrorMessage == ""))
            .ToListAsync(cancellationToken);
        foreach (var order in orders)
        {
            await FulfilmentService.StopUntilConfirmedAsync(db, order, config.DisplayName ?? config.ProviderKey, error: null, canFail: false);
        }
    }

    /// <summary>
    /// Orders sent through a store row without its own credentials went to the global 3PL account. Keep them linked to
    /// it, so that they can still be cancelled and updated once the store row is gone.
    /// </summary>
    private static async Task PointOrdersAtGlobalRowAsync(
        MerchelloDbContext db,
        FulfilmentProviderConfiguration storeRow,
        CancellationToken cancellationToken)
    {
        var globalId = await db.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .Where(c => c.StoreId == null && c.ProviderKey.ToLower() == storeRow.ProviderKey.ToLower())
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (globalId.HasValue)
        {
            await db.Orders
                .Where(o => o.FulfilmentProviderConfigurationId == storeRow.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.FulfilmentProviderConfigurationId, globalId), cancellationToken);
        }
        else
        {
            await StopUnfinishedOrdersAsync(db, storeRow, cancellationToken);
        }
    }

    /// <summary>
    /// Warehouses and suppliers are shared, so the other stores still need the provider when this row is gone. The links go
    /// to the global row, or to the row of a store that can send without it. When a store's row is the last one, staff must
    /// first choose another provider. Removing the global row without another one is the choice to send by hand.
    /// </summary>
    private static async Task MoveLinksAsync(
        MerchelloDbContext db,
        FulfilmentProviderConfiguration removed,
        Predicate<FulfilmentProviderConfiguration> canSendWithoutGlobalRow,
        CancellationToken cancellationToken)
    {
        var warehouses = db.Warehouses.Where(w => w.FulfilmentProviderConfigurationId == removed.Id);
        var suppliers = db.Suppliers.Where(s => s.DefaultFulfilmentProviderConfigurationId == removed.Id);
        var providerKey = removed.ProviderKey.ToLowerInvariant();
        var others = await db.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .AsNoTracking()
            .Where(c => c.Id != removed.Id && c.ProviderKey.ToLower() == providerKey)
            .OrderBy(c => c.CreateDate)
            .ToListAsync(cancellationToken);
        var next = others.Find(c => c.StoreId == null) ?? others.Find(canSendWithoutGlobalRow);
        if (next != null)
        {
            await warehouses.ExecuteUpdateAsync(
                s => s.SetProperty(w => w.FulfilmentProviderConfigurationId, (Guid?)next.Id), cancellationToken);
            await suppliers.ExecuteUpdateAsync(
                s => s.SetProperty(x => x.DefaultFulfilmentProviderConfigurationId, (Guid?)next.Id), cancellationToken);
            return;
        }

        if (removed.StoreId.HasValue)
        {
            var users = (await warehouses.Select(w => w.Name ?? w.Code ?? string.Empty).ToListAsync(cancellationToken))
                .Concat(await suppliers.Select(s => s.Name).ToListAsync(cancellationToken))
                .Order()
                .ToList();
            if (users.Count > 0)
            {
                throw FulfilmentAccountInUseException.ForWarehousesAndSuppliers(removed.DisplayName ?? removed.ProviderKey, users);
            }
        }
    }

    public void ClearCache()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        EvictAndRetireSlots(storeId: null);
    }

    private async Task ClearCacheAsync(Guid? targetStoreId, CancellationToken _)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        try
        {
            await _cacheLock.WaitAsync(CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            EvictAndRetireSlots(targetStoreId);
        }
        finally
        {
            try
            {
                _cacheLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if disposed concurrently
            }
        }
    }

    private void EvictAndRetireSlots(Guid? storeId)
    {
        Interlocked.Increment(ref _cacheVersion);

        if (storeId.HasValue && storeId.Value != Guid.Empty)
        {
            if (_storeCaches.TryRemove(storeId.Value, out var evictedSlot))
            {
                RetireSlot(evictedSlot);
            }
        }
        else
        {
            foreach (var key in _storeCaches.Keys.ToList())
            {
                if (_storeCaches.TryRemove(key, out var evictedSlot))
                {
                    RetireSlot(evictedSlot);
                }
            }
        }

        DrainExpiredRetiredSlots();
    }

    private void RetireSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredFulfilmentProvider> slot)
    {
        _retiredSlots.Enqueue((slot, DateTime.UtcNow));
    }

    private void DrainExpiredRetiredSlots()
    {
        var cutoffUtc = DateTime.UtcNow - RetiredSlotGracePeriod;
        while (_retiredSlots.TryPeek(out var oldest) && oldest.RetiredAtUtc <= cutoffUtc)
        {
            if (_retiredSlots.TryDequeue(out var dequeued))
            {
                DisposeSlot(dequeued.Slot);
            }
        }
    }

    private Task<ProviderRowWriter> CreateRowWriterAsync(Guid? targetStoreId, CancellationToken cancellationToken) =>
        ProviderRowWriter.CreateAsync(
            targetStoreId ?? Guid.Empty, // A change of the global account looks at the rows of the stores as well.
            async () => (await GetProvidersAsync(cancellationToken)).Select(p =>
                (p.Metadata.Key, ProviderCredentialResolver.IsBuiltIn(p.Provider), (Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>>)p.Provider.GetConfigurationFieldsAsync)),
            ProtectSettingsJson,
            json => UnprotectSettingsJson(json)!,
            cancellationToken);

    private string? ProtectSettingsJson(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return settingsJson;
        }

        return _settingsProtector.Protect(settingsJson);
    }

    private string? UnprotectSettingsJson(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson) || !_settingsProtector.IsProtected(settingsJson))
        {
            return settingsJson;
        }

        try
        {
            return _settingsProtector.Unprotect(settingsJson);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to decrypt fulfilment provider settings payload.");
            throw;
        }
    }

    private void DisposeProviders()
    {
        foreach (var key in _storeCaches.Keys.ToList())
        {
            if (_storeCaches.TryRemove(key, out var slot))
            {
                DisposeSlot(slot);
            }
        }

        while (_retiredSlots.TryDequeue(out var retired))
        {
            DisposeSlot(retired.Slot);
        }
    }

    private void DisposeSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredFulfilmentProvider> slot)
    {
        DisposeProviderList(slot.Providers);
        slot.ServiceScope.Dispose();
    }

    private void DisposeProviderList(IReadOnlyCollection<RegisteredFulfilmentProvider>? providers)
    {
        if (providers == null) return;

        foreach (var registered in providers)
        {
            DisposeProvider(registered.Provider, registered.Metadata.Key);
        }
    }

    private void DisposeProvider(IFulfilmentProvider provider, string? providerKey)
    {
        if (provider is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error disposing fulfilment provider {ProviderKey}", providerKey);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        DisposeProviders();

        if (_cacheLock.Wait(0))
        {
            _cacheLock.Release();
            _cacheLock.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private bool IsFeatureEnabled(string providerKey)
    {
        if (!string.Equals(providerKey, SupplierDirectProviderDefaults.ProviderKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return _settings.SupplierDirect.Enabled;
    }
}
