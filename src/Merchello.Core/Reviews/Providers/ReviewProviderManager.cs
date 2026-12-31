using System.Collections.Concurrent;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reviews.Providers;

public class ReviewProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IProviderSettingsProtector providerSettingsProtector,
    ILogger<ReviewProviderManager> logger,
    IStoreContext? storeContext = null,
    ICacheService? cacheService = null) : IReviewProviderManager, IDisposable
{
    private static readonly TimeSpan RetiredSlotGracePeriod = TimeSpan.FromMinutes(2);
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ProviderStoreScopeHelper.CacheSlot<RegisteredReviewProvider>> _storeCaches = new();
    private readonly ConcurrentQueue<(ProviderStoreScopeHelper.CacheSlot<RegisteredReviewProvider> Slot, DateTime RetiredAtUtc)> _retiredSlots = new();
    private long _cacheVersion;
    private int _disposed;

    public async Task<IReadOnlyCollection<RegisteredReviewProvider>> GetProvidersAsync(
        CancellationToken cancellationToken = default)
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
            List<RegisteredReviewProvider> registeredProviders = [];
            try
            {
                List<ReviewProviderSetting> settings;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    settings = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<ReviewProviderSetting>()
                            .AsNoTracking()
                            .Where(s => s.StoreId == null || (cacheKey != Guid.Empty && s.StoreId == cacheKey))
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                }

                var providerInstances = extensionManager.GetInstances<IReviewProvider>(
                        predicate: null,
                        useCaching: cacheKey == Guid.Empty,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<IReviewProvider>()
                    .ToList();

                HashSet<string> aliases = new(StringComparer.OrdinalIgnoreCase);

                foreach (var provider in providerInstances)
                {
                    var metadata = provider.Metadata;
                    if (string.IsNullOrWhiteSpace(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Review provider {ProviderType} has an empty alias and will be ignored.",
                            provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    if (!aliases.Add(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Duplicate review provider alias '{Alias}' detected. Provider {ProviderType} will be skipped.",
                            metadata.Alias,
                            provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    var (setting, settingsSource) = await ProviderCredentialResolver.ResolveAsync(
                        settings,
                        metadata.Alias,
                        cacheKey,
                        provider.GetConfigurationFieldsAsync,
                        DecryptSettingsJson,
                        followsGlobalSwitch: false,
                        cancellationToken,
                        isBuiltIn: ProviderCredentialResolver.IsBuiltIn(provider));

                    try
                    {
                        ReviewProviderConfiguration? configuration = null;
                        if (settingsSource != null && !string.IsNullOrWhiteSpace(settingsSource.SettingsJson))
                        {
                            var settingsJson = DecryptSettingsJson(settingsSource.SettingsJson);
                            configuration = new ReviewProviderConfiguration(settingsJson);
                        }

                        await provider.ConfigureAsync(configuration, cancellationToken);

                        if (configuration != null && setting != settingsSource)
                        {
                            // Callers merge this into what they save for the store, so it must not hold global secrets.
                            configuration = new ReviewProviderConfiguration(await ProviderCredentialResolver.WithoutSecretsAsync(
                                configuration.GetAll(),
                                provider.GetConfigurationFieldsAsync,
                                cancellationToken));
                        }

                        registeredProviders.Add(new RegisteredReviewProvider(provider, setting, configuration));
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to configure review provider '{Alias}'. Provider will be skipped.",
                            metadata.Alias);
                        DisposeProvider(provider, metadata.Alias);
                    }
                }

                var newSlot = new ProviderStoreScopeHelper.CacheSlot<RegisteredReviewProvider>(registeredProviders, newScope);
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

    public async Task<RegisteredReviewProvider?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default)
    {
        var providers = await GetProvidersAsync(cancellationToken);
        var active = providers.FirstOrDefault(p => p.IsActive);
        if (active is { Setting.CannotRun: false })
        {
            return active;
        }

        // Check if another provider is persisted as active (e.g. failed decryption/configuration)
        var cacheKey = ProviderStoreScopeHelper.ResolveCacheKey(storeContext);
        if (await HasPersistedActiveProviderSettingAsync(cacheKey, cancellationToken))
        {
            logger.LogWarning(
                "A persisted active review provider exists for scope {ScopeKey} but failed to load; falling back to built-in native provider without modifying persisted state.",
                cacheKey);
            return providers.FirstOrDefault(p =>
                string.Equals(p.Metadata.Alias, Constants.ReviewProviders.Aliases.Merchello, StringComparison.OrdinalIgnoreCase));
        }

        // Auto-select built-in native reviews provider on first use
        var nativeProvider = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, Constants.ReviewProviders.Aliases.Merchello, StringComparison.OrdinalIgnoreCase));

        return nativeProvider;
    }

    public async Task<bool> SetActiveProviderAsync(
        string alias,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        var providers = await GetProvidersAsync(cancellationToken);
        var target = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

        if (target == null)
        {
            logger.LogWarning("Cannot activate unknown review provider '{Alias}'.", alias);
            return false;
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await ProviderRowWriter.WriteAsync<bool>(scope, async db =>
                    {
                        var now = DateTime.UtcNow;

                        var scopedSettings = await db.ProviderConfigurations
                            .OfType<ReviewProviderSetting>()
                            .Where(s => s.StoreId == targetStoreId)
                            .ToListAsync(cancellationToken);

                        foreach (var setting in scopedSettings)
                        {
                            var shouldEnable = string.Equals(
                                setting.ProviderKey,
                                target.Metadata.Alias,
                                StringComparison.OrdinalIgnoreCase);

                            if (setting.IsEnabled != shouldEnable)
                            {
                                rowWriter.RecordSettingsInUse(setting);
                                setting.IsEnabled = shouldEnable;
                                setting.UpdateDate = now;
                            }
                        }

                        if (targetStoreId.HasValue)
                        {
                            var globalActive = await db.ProviderConfigurations
                                .OfType<ReviewProviderSetting>()
                                .AsNoTracking()
                                .Where(s => s.StoreId == null && s.IsEnabled)
                                .ToListAsync(cancellationToken);

                            foreach (var globalSetting in globalActive)
                            {
                                if (string.Equals(globalSetting.ProviderKey, target.Metadata.Alias, StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                var hasOverride = scopedSettings.Any(s =>
                                    string.Equals(s.ProviderKey, globalSetting.ProviderKey, StringComparison.OrdinalIgnoreCase));

                                if (!hasOverride)
                                {
                                    var shadow = new ReviewProviderSetting
                                    {
                                        StoreId = targetStoreId,
                                        ProviderKey = globalSetting.ProviderKey,
                                        DisplayName = globalSetting.DisplayName,
                                        IsEnabled = false,
                                        CreateDate = now,
                                        UpdateDate = now
                                    };
                                    rowWriter.UseGlobal(shadow);
                                    db.ProviderConfigurations.Add(shadow);
                                }
                            }
                        }

                        var existingTarget = scopedSettings.FirstOrDefault(s =>
                            string.Equals(s.ProviderKey, target.Metadata.Alias, StringComparison.OrdinalIgnoreCase));

                        if (existingTarget == null)
                        {
                            var added = new ReviewProviderSetting
                            {
                                StoreId = targetStoreId,
                                ProviderKey = target.Metadata.Alias,
                                DisplayName = target.Metadata.DisplayName,
                                IsEnabled = true,
                                CreateDate = now,
                                UpdateDate = now
                            };
                            rowWriter.UseGlobal(added);
                            db.ProviderConfigurations.Add(added);
                        }

                        await ProviderRowWriter.SaveAsync(db, cancellationToken);
                        return true;
                    });
                    scope.Complete();
                }

                await RefreshCacheAsync(targetStoreId, cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (attempt == 0)
            {
                logger.LogWarning(ex, "Concurrent update while activating review provider '{Alias}'; retrying once.", alias);
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<bool> UseGlobalSettingsAsync(string alias, CancellationToken cancellationToken = default)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        if (string.IsNullOrWhiteSpace(alias) || !targetStoreId.HasValue)
        {
            return false;
        }

        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);
        await rowWriter.UseGlobalAsync<ReviewProviderSetting>(efCoreScopeProvider, targetStoreId.Value, alias, cancellationToken);
        await RefreshCacheAsync(targetStoreId, CancellationToken.None);
        return true;
    }

    public async Task<bool> SaveProviderSettingsAsync(
        string alias,
        Dictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        var providers = await GetProvidersAsync(cancellationToken);
        var target = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

        if (target == null)
        {
            logger.LogWarning("Cannot save settings for unknown review provider '{Alias}'.", alias);
            return false;
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);
        var json = new ReviewProviderConfiguration(settings).ToJson();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await ProviderRowWriter.WriteAsync<bool>(scope, async db =>
                    {
                        var now = DateTime.UtcNow;
                        var existing = await db.ProviderConfigurations
                            .OfType<ReviewProviderSetting>()
                            .FirstOrDefaultAsync(
                                s => s.StoreId == targetStoreId && s.ProviderKey == target.Metadata.Alias,
                                cancellationToken);

                        if (existing == null)
                        {
                            var inheritEnabled = false;
                            if (targetStoreId.HasValue)
                            {
                                var globalRow = await db.ProviderConfigurations
                                    .OfType<ReviewProviderSetting>()
                                    .AsNoTracking()
                                    .FirstOrDefaultAsync(
                                        s => s.StoreId == null && s.ProviderKey == target.Metadata.Alias,
                                        cancellationToken);
                                inheritEnabled = globalRow?.IsEnabled ?? false;
                            }

                            var added = new ReviewProviderSetting
                            {
                                StoreId = targetStoreId,
                                ProviderKey = target.Metadata.Alias,
                                DisplayName = target.Metadata.DisplayName,
                                IsEnabled = inheritEnabled,
                                CreateDate = now,
                                UpdateDate = now
                            };
                            rowWriter.SetSettings(added, json, isNewRow: true);
                            db.ProviderConfigurations.Add(added);
                        }
                        else
                        {
                            rowWriter.SetSettings(existing, json, isNewRow: false);
                            existing.DisplayName = target.Metadata.DisplayName;
                            existing.UpdateDate = now;
                        }

                        await ProviderRowWriter.SaveAsync(db, cancellationToken);
                        return true;
                    });
                    scope.Complete();
                }

                await RefreshCacheAsync(targetStoreId, cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (attempt == 0)
            {
                logger.LogWarning(ex, "Concurrent update while saving review provider '{Alias}' settings; retrying once.", alias);
            }
        }

        return false;
    }

    public void RefreshCache()
    {
        Interlocked.Increment(ref _cacheVersion);
        foreach (var key in _storeCaches.Keys.ToList())
        {
            if (_storeCaches.TryRemove(key, out var slot))
            {
                RetireSlot(slot);
            }
        }
    }

    public async Task RefreshCacheAsync(Guid? storeId = null, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _cacheVersion);

        if (storeId.HasValue && storeId.Value != Guid.Empty)
        {
            if (_storeCaches.TryRemove(storeId.Value, out var slot))
            {
                RetireSlot(slot);
            }
        }
        else
        {
            foreach (var key in _storeCaches.Keys.ToList())
            {
                if (_storeCaches.TryRemove(key, out var slot))
                {
                    RetireSlot(slot);
                }
            }
        }

        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Reviews, cancellationToken);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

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

        _cacheLock.Dispose();
    }

    private async Task<bool> HasPersistedActiveProviderSettingAsync(Guid cacheKey, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var settings = await scope.ExecuteWithContextAsync(async db =>
            await db.ProviderConfigurations
                .OfType<ReviewProviderSetting>()
                .AsNoTracking()
                .Where(s => s.StoreId == null || (cacheKey != Guid.Empty && s.StoreId == cacheKey))
                .ToListAsync(cancellationToken));
        scope.Complete();

        var keys = settings.Select(s => s.ProviderKey).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
        {
            var effective = ProviderStoreScopeHelper.SelectEffectiveSetting(settings, key, cacheKey);
            if (effective?.IsEnabled == true)
            {
                return true;
            }
        }

        return false;
    }

    private Task<ProviderRowWriter> CreateRowWriterAsync(Guid? targetStoreId, CancellationToken cancellationToken) =>
        ProviderRowWriter.CreateAsync(
            targetStoreId,
            async () => (await GetProvidersAsync(cancellationToken)).Select(p =>
                (p.Metadata.Alias, ProviderCredentialResolver.IsBuiltIn(p.Provider), (Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>>)p.Provider.GetConfigurationFieldsAsync)),
            _settingsProtector.Protect,
            DecryptSettingsJson,
            cancellationToken);

    private string DecryptSettingsJson(string settingsJson)
    {
        if (!_settingsProtector.IsProtected(settingsJson))
        {
            return settingsJson;
        }

        return _settingsProtector.Unprotect(settingsJson);
    }

    private void RetireSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredReviewProvider> slot)
    {
        _retiredSlots.Enqueue((slot, DateTime.UtcNow));
        DrainExpiredRetiredSlots();
    }

    private void DrainExpiredRetiredSlots()
    {
        var cutoff = DateTime.UtcNow - RetiredSlotGracePeriod;
        while (_retiredSlots.TryPeek(out var head) && head.RetiredAtUtc <= cutoff)
        {
            if (_retiredSlots.TryDequeue(out var expired))
            {
                DisposeSlot(expired.Slot);
            }
        }
    }

    private void DisposeSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredReviewProvider> slot)
    {
        DisposeProviderList(slot.Providers);
        try
        {
            slot.ServiceScope.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error disposing retired review provider service scope.");
        }
    }

    private void DisposeProviderList(IEnumerable<RegisteredReviewProvider> providers)
    {
        foreach (var registered in providers)
        {
            DisposeProvider(registered.Provider, registered.Metadata.Alias);
        }
    }

    private void DisposeProvider(IReviewProvider provider, string? alias)
    {
        if (provider is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Error disposing review provider '{Alias}'.", alias);
            }
        }
    }
}
