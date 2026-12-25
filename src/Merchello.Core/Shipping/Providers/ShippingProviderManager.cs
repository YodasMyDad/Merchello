using System.Collections.Concurrent;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Shipping.Providers;

/// <summary>
/// Discovers and configures shipping provider implementations.
/// </summary>
public class ShippingProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<ShippingProviderManager> logger,
    IProviderSettingsProtector? providerSettingsProtector = null,
    ICacheService? cacheService = null,
    IStoreContext? storeContext = null) : IShippingProviderManager, IDisposable
{
    private static readonly TimeSpan RetiredSlotGracePeriod = TimeSpan.FromMinutes(1);
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ProviderStoreScopeHelper.CacheSlot<RegisteredShippingProvider>> _storeCaches = new();
    private readonly ConcurrentQueue<(ProviderStoreScopeHelper.CacheSlot<RegisteredShippingProvider> Slot, DateTime RetiredAtUtc)> _retiredSlots = new();
    private long _cacheVersion;
    private int _disposed;

    public async Task<IReadOnlyCollection<RegisteredShippingProvider>> GetProvidersAsync(CancellationToken cancellationToken = default)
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
            List<RegisteredShippingProvider> registeredProviders = [];
            try
            {
                List<ShippingProviderConfiguration> configurations;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    configurations = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<ShippingProviderConfiguration>()
                            .AsNoTracking()
                            .Where(c => c.StoreId == null || (cacheKey != Guid.Empty && c.StoreId == cacheKey))
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                }

                var providerInstances = extensionManager.GetInstances<IShippingProvider>(
                        predicate: null,
                        useCaching: cacheKey == Guid.Empty,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<IShippingProvider>()
                    .ToList();

                HashSet<string> keys = new(StringComparer.OrdinalIgnoreCase);

                foreach (var provider in providerInstances)
                {
                    var metadata = provider.Metadata;
                    if (string.IsNullOrWhiteSpace(metadata.Key))
                    {
                        logger.LogWarning("Shipping provider {ProviderType} has an empty metadata key and will be ignored.", provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Key);
                        continue;
                    }

                    if (!keys.Add(metadata.Key))
                    {
                        logger.LogWarning("Duplicate shipping provider key '{ProviderKey}' detected. Provider {ProviderType} will be skipped.", metadata.Key, provider.GetType().FullName);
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
                            // Only the store's own provider instance sees the global settings, never the registered row.
                            await provider.ConfigureAsync(new ShippingProviderConfiguration
                            {
                                Id = configuration!.Id,
                                StoreId = configuration.StoreId,
                                ProviderKey = configuration.ProviderKey,
                                DisplayName = configuration.DisplayName,
                                IsEnabled = configuration.IsEnabled,
                                SettingsJson = UnprotectSettingsJson(settingsSource?.SettingsJson),
                                SortOrder = configuration.SortOrder,
                                CreateDate = configuration.CreateDate,
                                UpdateDate = configuration.UpdateDate,
                                UsesGlobalConfiguration = true
                            }, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to configure shipping provider {ProviderKey}. Provider will be skipped.", metadata.Key);
                        DisposeProvider(provider, metadata.Key);
                        continue;
                    }

                    registeredProviders.Add(new RegisteredShippingProvider(provider, configuration));
                }

                var newSlot = new ProviderStoreScopeHelper.CacheSlot<RegisteredShippingProvider>(registeredProviders, newScope);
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

    public async Task<IReadOnlyCollection<RegisteredShippingProvider>> GetEnabledProvidersAsync(CancellationToken cancellationToken = default)
    {
        var providers = await GetProvidersAsync(cancellationToken);
        return providers
            .Where(p => p.IsEnabled)
            .OrderBy(p => p.SortOrder)
            .ToList();
    }

    public async Task<RegisteredShippingProvider?> GetProviderAsync(string providerKey, bool requireEnabled = true, CancellationToken cancellationToken = default)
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

    public async Task<ShippingProviderConfiguration> SaveConfigurationAsync(ShippingProviderConfiguration configuration, CancellationToken cancellationToken = default)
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

        void ApplySettings(ShippingProviderConfiguration row, bool isNewRow)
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

        async Task<ShippingProviderConfiguration> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();

            var saved = await ProviderRowWriter.WriteAsync(scope, async db =>
            {
                var allConfigs = await db.ProviderConfigurations
                    .OfType<ShippingProviderConfiguration>()
                    .Where(c => c.StoreId == targetStoreId)
                    .ToListAsync(cancellationToken);

                var isGlobalEnabled = await ProviderRowWriter.GetGlobalSwitchAsync<ShippingProviderConfiguration>(
                    db, targetStoreId, normalizedKey, cancellationToken);
                var existing = allConfigs.FirstOrDefault(c => c.Id == configuration.Id)
                    ?? allConfigs.FirstOrDefault(c =>
                        string.Equals(c.ProviderKey, normalizedKey, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.DisplayName = configuration.DisplayName;
                    existing.IsEnabled = configuration.IsEnabled;
                    existing.SortOrder = configuration.SortOrder;
                    existing.UpdateDate = DateTime.UtcNow;
                    ApplySettings(existing, isNewRow: false);
                    rowWriter.SetEnabled(existing, configuration.IsEnabled, isGlobalEnabled);
                    await ProviderRowWriter.SaveAsync(db, cancellationToken);
                    return existing;
                }

                var entityToAdd = new ShippingProviderConfiguration
                {
                    Id = targetStoreId.HasValue ? Shared.Extensions.GuidExtensions.NewSequentialGuid : configuration.Id,
                    StoreId = targetStoreId,
                    ProviderKey = normalizedKey,
                    DisplayName = configuration.DisplayName,
                    IsEnabled = configuration.IsEnabled,
                    SortOrder = configuration.SortOrder,
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                };
                ApplySettings(entityToAdd, isNewRow: true);
                rowWriter.SetEnabled(entityToAdd, configuration.IsEnabled, isGlobalEnabled);
                db.ProviderConfigurations.Add(entityToAdd);
                await ProviderRowWriter.SaveAsync(db, cancellationToken);
                return entityToAdd;
            });

            scope.Complete();
            return saved;
        }

        ShippingProviderConfiguration result;
        try
        {
            result = await PersistAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Concurrent write detected when saving shipping provider '{ProviderKey}'. Retrying as update.", normalizedKey);
            result = await PersistAsync();
        }

        await ClearCacheAsync(targetStoreId);
        await InvalidateShippingQuotesCacheAsync();

        return new ShippingProviderConfiguration
        {
            Id = result.Id,
            StoreId = result.StoreId,
            ProviderKey = result.ProviderKey,
            DisplayName = result.DisplayName,
            IsEnabled = result.IsEnabled,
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
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await ProviderRowWriter.WriteAsync(scope, async db =>
            {
                var config = await db.ProviderConfigurations
                    .OfType<ShippingProviderConfiguration>()
                    .FirstOrDefaultAsync(c => c.Id == configurationId, cancellationToken);

                if (config == null ||
                    (config.StoreId.HasValue && config.StoreId != targetStoreId))
                {
                    return false;
                }

                if (targetStoreId.HasValue && !config.StoreId.HasValue)
                {
                    var existingOverride = await db.ProviderConfigurations
                        .OfType<ShippingProviderConfiguration>()
                        .FirstOrDefaultAsync(
                            c => c.StoreId == targetStoreId && c.ProviderKey == config.ProviderKey,
                            cancellationToken);
                    if (existingOverride == null)
                    {
                        existingOverride = new ShippingProviderConfiguration
                        {
                            Id = GuidExtensions.NewSequentialGuid,
                            StoreId = targetStoreId,
                            ProviderKey = config.ProviderKey,
                            DisplayName = config.DisplayName,
                            IsEnabled = enabled,
                            SortOrder = config.SortOrder,
                            CreateDate = DateTime.UtcNow
                        };
                        rowWriter.UseGlobal(existingOverride);
                        db.ProviderConfigurations.Add(existingOverride);
                    }

                    rowWriter.SetEnabled(existingOverride, enabled, config.IsEnabled);
                    existingOverride.UpdateDate = DateTime.UtcNow;
                }
                else
                {
                    var isGlobalEnabled = await ProviderRowWriter.GetGlobalSwitchAsync<ShippingProviderConfiguration>(
                        db, config.StoreId, config.ProviderKey, cancellationToken);
                    rowWriter.SetEnabled(config, enabled, isGlobalEnabled);
                    config.UpdateDate = DateTime.UtcNow;
                }

                await ProviderRowWriter.SaveAsync(db, cancellationToken);
                return true;
            });

            scope.Complete();
        }

        await ClearCacheAsync(targetStoreId);
        if (success)
        {
            await InvalidateShippingQuotesCacheAsync();
        }

        return success;
    }

    public async Task<CrudResult<bool>> UpdateSortOrderAsync(IEnumerable<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);
        var idList = orderedIds.Distinct().ToList();

        if (idList.Count == 0)
        {
            result.AddErrorMessage("No shipping provider IDs were provided for reordering.");
            return result;
        }

        try
        {
            bool success;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                success = await ProviderRowWriter.WriteAsync<bool>(scope, async db =>
                {
                    var matchingConfigs = await db.ProviderConfigurations
                        .OfType<ShippingProviderConfiguration>()
                        .Where(c => idList.Contains(c.Id) &&
                                    (c.StoreId == targetStoreId || (targetStoreId.HasValue && c.StoreId == null)))
                        .ToListAsync(cancellationToken);

                    if (matchingConfigs.Count == 0)
                    {
                        result.AddErrorMessage("No matching shipping provider configurations were found for reordering.");
                        return false;
                    }

                    Dictionary<string, ShippingProviderConfiguration> existingStoreOverridesByKey = new(StringComparer.OrdinalIgnoreCase);
                    if (targetStoreId.HasValue)
                    {
                        var storeOverrides = await db.ProviderConfigurations
                            .OfType<ShippingProviderConfiguration>()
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
                                var createdOverride = new ShippingProviderConfiguration
                                {
                                    Id = GuidExtensions.NewSequentialGuid,
                                    StoreId = targetStoreId,
                                    ProviderKey = config.ProviderKey,
                                    DisplayName = config.DisplayName,
                                    IsEnabled = rowWriter.IsNewRowEnabled(config),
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
                    result.ResultObject = true;
                    return true;
                });

                // Complete scope even on read-only early exit so ambient parent scopes are never poisoned
                scope.Complete();
            }

            if (!success)
            {
                return result;
            }

            await ClearCacheAsync(targetStoreId);
            await InvalidateShippingQuotesCacheAsync();
            return result;
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Failed to reorder shipping providers.");
            result.AddErrorMessage("Failed to reorder shipping providers due to a database update error.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while reordering shipping providers.");
            result.AddErrorMessage("An unexpected error occurred while reordering shipping providers.");
        }

        return result;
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
                    .OfType<ShippingProviderConfiguration>()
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

        await ClearCacheAsync(targetStoreId);
        if (success)
        {
            await InvalidateShippingQuotesCacheAsync();
        }

        return success;
    }

    // Runs after the configuration write has committed: never observe the request token, or an aborted
    // request would leave stale quotes cached.
    private async Task InvalidateShippingQuotesCacheAsync()
    {
        if (cacheService == null)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to invalidate cached shipping quotes after provider configuration change.");
        }
    }

    public void ClearCache()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        EvictAndRetireSlots(storeId: null);
    }

    // Runs after the configuration write has committed: never observe the request token, or an aborted
    // request would leave the just-saved configuration stale in this node's provider cache.
    private async Task ClearCacheAsync(Guid? targetStoreId)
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

    private void RetireSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredShippingProvider> slot)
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
            targetStoreId,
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
            logger.LogError(ex, "Failed to decrypt shipping provider settings payload.");
            throw;
        }
    }

    /// <summary>
    /// Disposes all cached providers that implement IDisposable.
    /// </summary>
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

    private void DisposeSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredShippingProvider> slot)
    {
        DisposeProviderList(slot.Providers);
        slot.ServiceScope.Dispose();
    }

    private void DisposeProviderList(IReadOnlyCollection<RegisteredShippingProvider>? providers)
    {
        if (providers == null) return;

        foreach (var registered in providers)
        {
            DisposeProvider(registered.Provider, registered.Metadata.Key);
        }
    }

    private void DisposeProvider(IShippingProvider provider, string? providerKey)
    {
        if (provider is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error disposing shipping provider {ProviderKey}", providerKey);
            }
        }
    }

    /// <summary>
    /// Disposes resources used by the manager.
    /// </summary>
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
}
