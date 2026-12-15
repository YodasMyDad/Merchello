using System.Collections.Concurrent;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Shared.Reflection;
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
    IStoreContext? storeContext = null) : IFulfilmentProviderManager, IDisposable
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

                    var configuration = ProviderStoreScopeHelper.SelectEffectiveSetting(configurations, metadata.Key, cacheKey);

                    try
                    {
                        if (configuration != null && !string.IsNullOrWhiteSpace(configuration.SettingsJson))
                        {
                            configuration.SettingsJson = UnprotectSettingsJson(configuration.SettingsJson);
                        }

                        await provider.ConfigureAsync(configuration, cancellationToken);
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
        return providers.FirstOrDefault(p => p.Configuration?.Id == configurationId);
    }

    public async Task<FulfilmentProviderConfiguration> SaveConfigurationAsync(FulfilmentProviderConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var normalizedKey = configuration.ProviderKey.Trim().ToLowerInvariant();
        var plaintextSettings = UnprotectSettingsJson(configuration.SettingsJson);
        var protectedSettings = ProtectSettingsJson(plaintextSettings);

        var ambientTargetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var targetStoreId = ambientTargetStoreId ?? configuration.StoreId;

        async Task<FulfilmentProviderConfiguration> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();

            var saved = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var allConfigs = await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .Where(c => c.StoreId == targetStoreId)
                    .ToListAsync(cancellationToken);

                var existing = allConfigs.FirstOrDefault(c => c.Id == configuration.Id)
                    ?? allConfigs.FirstOrDefault(c =>
                        string.Equals(c.ProviderKey, normalizedKey, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.DisplayName = configuration.DisplayName;
                    existing.IsEnabled = configuration.IsEnabled;
                    existing.InventorySyncMode = configuration.InventorySyncMode;
                    existing.SettingsJson = protectedSettings;
                    existing.SortOrder = configuration.SortOrder;
                    existing.UpdateDate = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                    return existing;
                }

                var entityToAdd = new FulfilmentProviderConfiguration
                {
                    Id = targetStoreId.HasValue ? Shared.Extensions.GuidExtensions.NewSequentialGuid : configuration.Id,
                    StoreId = targetStoreId,
                    ProviderKey = normalizedKey,
                    DisplayName = configuration.DisplayName,
                    IsEnabled = configuration.IsEnabled,
                    InventorySyncMode = configuration.InventorySyncMode,
                    SettingsJson = protectedSettings,
                    SortOrder = configuration.SortOrder,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                };
                db.ProviderConfigurations.Add(entityToAdd);
                await db.SaveChangesAsync(cancellationToken);
                return entityToAdd;
            });

            scope.Complete();
            return saved;
        }

        FulfilmentProviderConfiguration result;
        try
        {
            result = await PersistAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Concurrent write detected when saving fulfilment provider '{ProviderKey}'. Retrying as update.", normalizedKey);
            result = await PersistAsync();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);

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
        bool success;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var config = await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .FirstOrDefaultAsync(c => c.Id == configurationId, cancellationToken);

                if (config == null ||
                    (config.StoreId.HasValue && config.StoreId != targetStoreId))
                {
                    return false;
                }

                if (targetStoreId.HasValue && !config.StoreId.HasValue)
                {
                    var existingOverride = await db.ProviderConfigurations
                        .OfType<FulfilmentProviderConfiguration>()
                        .FirstOrDefaultAsync(
                            c => c.StoreId == targetStoreId && c.ProviderKey == config.ProviderKey,
                            cancellationToken);
                    if (existingOverride != null)
                    {
                        existingOverride.IsEnabled = enabled;
                        existingOverride.UpdateDate = DateTime.UtcNow;
                    }
                    else
                    {
                        db.ProviderConfigurations.Add(new FulfilmentProviderConfiguration
                        {
                            Id = Shared.Extensions.GuidExtensions.NewSequentialGuid,
                            StoreId = targetStoreId,
                            ProviderKey = config.ProviderKey,
                            DisplayName = config.DisplayName,
                            IsEnabled = enabled,
                            InventorySyncMode = config.InventorySyncMode,
                            // Never clone global credentials into a store shadow or override row.
                            SettingsJson = null,
                            SortOrder = config.SortOrder,
                            CreateDate = DateTime.UtcNow,
                            UpdateDate = DateTime.UtcNow
                        });
                    }
                }
                else
                {
                    config.IsEnabled = enabled;
                    config.UpdateDate = DateTime.UtcNow;
                }

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            scope.Complete();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);
        return success;
    }

    public async Task UpdateSortOrderAsync(IEnumerable<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var idList = orderedIds.Distinct().ToList();

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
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
                                IsEnabled = config.IsEnabled,
                                InventorySyncMode = config.InventorySyncMode,
                                // Never clone global credentials into a store shadow or override row.
                                SettingsJson = null,
                                SortOrder = i,
                                CreateDate = now,
                                UpdateDate = now
                            };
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

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            scope.Complete();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);
    }

    public async Task<bool> DeleteConfigurationAsync(Guid configurationId, CancellationToken cancellationToken = default)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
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

                db.ProviderConfigurations.Remove(config);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            scope.Complete();
        }

        await ClearCacheAsync(targetStoreId, cancellationToken);
        return success;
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

        _cacheLock.Wait();
        try
        {
            DisposeProviders();
        }
        finally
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
