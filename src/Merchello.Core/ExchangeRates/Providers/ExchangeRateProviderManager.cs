using System.Collections.Concurrent;
using Merchello.Core.Data;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ExchangeRates.Providers;

public class ExchangeRateProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<ExchangeRateProviderManager> logger,
    IProviderSettingsProtector? providerSettingsProtector = null,
    IStoreContext? storeContext = null) : IExchangeRateProviderManager, IDisposable
{
    private static readonly TimeSpan RetiredSlotGracePeriod = TimeSpan.FromMinutes(2);
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ProviderStoreScopeHelper.CacheSlot<RegisteredExchangeRateProvider>> _storeCaches = new();
    private readonly ConcurrentQueue<(ProviderStoreScopeHelper.CacheSlot<RegisteredExchangeRateProvider> Slot, DateTime RetiredAtUtc)> _retiredSlots = new();
    private long _cacheVersion;
    private int _disposed;

    public async Task<IReadOnlyCollection<RegisteredExchangeRateProvider>> GetProvidersAsync(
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
            List<RegisteredExchangeRateProvider> registeredProviders = [];
            try
            {
                List<ExchangeRateProviderSetting> settings;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    settings = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<ExchangeRateProviderSetting>()
                            .AsNoTracking()
                            .Where(s => s.StoreId == null || (cacheKey != Guid.Empty && s.StoreId == cacheKey))
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                }

                var providerInstances = extensionManager.GetInstances<IExchangeRateProvider>(
                        predicate: null,
                        useCaching: cacheKey == Guid.Empty,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<IExchangeRateProvider>()
                    .ToList();

                HashSet<string> aliases = new(StringComparer.OrdinalIgnoreCase);

                foreach (var provider in providerInstances)
                {
                    var metadata = provider.Metadata;
                    if (string.IsNullOrWhiteSpace(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Exchange rate provider {ProviderType} has an empty alias and will be ignored.",
                            provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    if (!aliases.Add(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Duplicate exchange rate provider alias '{Alias}' detected. Provider {ProviderType} will be skipped.",
                            metadata.Alias, provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    var (setting, settingsSource) = await ProviderCredentialResolver.ResolveAsync(
                        settings,
                        metadata.Alias,
                        cacheKey,
                        provider.GetConfigurationFieldsAsync,
                        UnprotectSettingsJson,
                        followsGlobalSwitch: false,
                        cancellationToken,
                        isBuiltIn: ProviderCredentialResolver.IsBuiltIn(provider));

                    try
                    {
                        ExchangeRateProviderConfiguration? configuration = null;
                        if (settingsSource != null && !string.IsNullOrWhiteSpace(settingsSource.SettingsJson))
                        {
                            var decryptedJson = UnprotectSettingsJson(settingsSource.SettingsJson);
                            if (setting == settingsSource)
                            {
                                setting.SettingsJson = decryptedJson;
                            }

                            configuration = new ExchangeRateProviderConfiguration(decryptedJson);
                        }

                        await provider.ConfigureAsync(configuration, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to configure exchange rate provider '{Alias}'. Provider will be skipped.",
                            metadata.Alias);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    registeredProviders.Add(new RegisteredExchangeRateProvider(provider, setting));
                }

                var newSlot = new ProviderStoreScopeHelper.CacheSlot<RegisteredExchangeRateProvider>(registeredProviders, newScope);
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

    public async Task<RegisteredExchangeRateProvider?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default)
    {
        var cacheKey = ProviderStoreScopeHelper.ResolveCacheKey(storeContext);
        var providers = await GetProvidersAsync(cancellationToken);
        var active = (cacheKey != Guid.Empty
                ? providers.FirstOrDefault(p => p.IsActive && p.Setting?.StoreId == cacheKey)
                : null)
            ?? providers.FirstOrDefault(p => p.IsActive);
        if (active != null)
        {
            return active.Setting is { CannotRun: true } ? null : active;
        }

        // Never overwrite an already-persisted active exchange rate provider (for example, if it failed
        // decryption or plugin loading) with a default fallback (S03-09).
        if (await HasPersistedActiveProviderSettingAsync(cacheKey, cancellationToken))
        {
            logger.LogError(
                "An active exchange rate provider is configured in the database for store scope {StoreScope}, but could not be loaded (check DataProtection keys or provider configuration). Skipping default fallback to avoid overwriting persisted settings.",
                cacheKey == Guid.Empty ? "global" : cacheKey.ToString());
            return null;
        }

        var defaultProvider = providers
            .OrderBy(p => !string.Equals(p.Metadata.Alias, "frankfurter", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

        if (defaultProvider == null)
        {
            return null;
        }

        var activated = await SetActiveProviderAsync(defaultProvider.Metadata.Alias, cancellationToken);
        if (!activated)
        {
            return null;
        }

        await RefreshCacheAsync(cacheKey == Guid.Empty ? null : cacheKey, cancellationToken);
        providers = await GetProvidersAsync(cancellationToken);
        return (cacheKey != Guid.Empty
                ? providers.FirstOrDefault(p => p.IsActive && p.Setting?.StoreId == cacheKey)
                : null)
               ?? providers.FirstOrDefault(p => p.IsActive)
               ?? providers.FirstOrDefault(p =>
                   string.Equals(p.Metadata.Alias, defaultProvider.Metadata.Alias, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> HasPersistedActiveProviderSettingAsync(
        Guid cacheKey,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var settings = await scope.ExecuteWithContextAsync(async db =>
            await db.ProviderConfigurations
                .OfType<ExchangeRateProviderSetting>()
                .AsNoTracking()
                .Where(s => s.StoreId == null || (cacheKey != Guid.Empty && s.StoreId == cacheKey))
                .ToListAsync(cancellationToken));
        scope.Complete();

        var effectiveSettings = settings
            .Select(s => s.ProviderKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(alias => ProviderStoreScopeHelper.SelectEffectiveSetting(settings, alias, cacheKey));

        return effectiveSettings.Any(s => s is { IsEnabled: true });
    }

    public async Task<bool> SetActiveProviderAsync(
        string alias,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        var normalizedAlias = alias.Trim().ToLowerInvariant();

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);

        async Task<bool> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var saved = await ProviderRowWriter.WriteAsync(scope, async db =>
            {
                var allSettings = await db.ProviderConfigurations
                    .OfType<ExchangeRateProviderSetting>()
                    .Where(s => s.StoreId == targetStoreId || (targetStoreId.HasValue && s.StoreId == null && s.IsEnabled))
                    .ToListAsync(cancellationToken);

                var scopedSettings = allSettings.Where(s => s.StoreId == targetStoreId).ToList();
                foreach (var setting in scopedSettings.Where(s => s.IsEnabled))
                {
                    rowWriter.RecordSettingsInUse(setting);
                    setting.IsEnabled = false;
                    setting.UpdateDate = DateTime.UtcNow;
                }

                if (targetStoreId.HasValue)
                {
                    var globalActive = allSettings.Where(s => !s.StoreId.HasValue && s.IsEnabled).ToList();
                    foreach (var globalSetting in globalActive)
                    {
                        if (string.Equals(globalSetting.ProviderKey, normalizedAlias, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var existingShadow = scopedSettings.FirstOrDefault(s =>
                            string.Equals(s.ProviderKey, globalSetting.ProviderKey, StringComparison.OrdinalIgnoreCase));
                        if (existingShadow == null)
                        {
                            var shadow = new ExchangeRateProviderSetting
                            {
                                StoreId = targetStoreId,
                                ProviderKey = globalSetting.ProviderKey,
                                IsEnabled = false,
                                CreateDate = DateTime.UtcNow,
                                UpdateDate = DateTime.UtcNow
                            };
                            rowWriter.UseGlobal(shadow);
                            db.ProviderConfigurations.Add(shadow);
                            scopedSettings.Add(shadow);
                        }
                        else
                        {
                            existingShadow.IsEnabled = false;
                            existingShadow.UpdateDate = DateTime.UtcNow;
                        }
                    }
                }

                var target = scopedSettings.FirstOrDefault(s =>
                    string.Equals(s.ProviderKey, normalizedAlias, StringComparison.OrdinalIgnoreCase));

                if (target == null)
                {
                    target = new ExchangeRateProviderSetting
                    {
                        StoreId = targetStoreId,
                        ProviderKey = normalizedAlias,
                        IsEnabled = true,
                        CreateDate = DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    };
                    rowWriter.UseGlobal(target);
                    db.ProviderConfigurations.Add(target);
                }
                else
                {
                    rowWriter.RecordSettingsInUse(target);
                    target.IsEnabled = true;
                    target.UpdateDate = DateTime.UtcNow;
                }

                await ProviderRowWriter.SaveAsync(db, cancellationToken);
                return true;
            });
            scope.Complete();
            return saved;
        }

        bool success;
        try
        {
            success = await PersistAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Concurrent write detected when activating exchange rate provider '{Alias}'. Retrying.", normalizedAlias);
            success = await PersistAsync();
        }

        if (success)
        {
            await RefreshCacheAsync(targetStoreId, cancellationToken);
        }

        return success;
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
        await rowWriter.UseGlobalAsync<ExchangeRateProviderSetting>(efCoreScopeProvider, targetStoreId.Value, alias, cancellationToken);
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

        var normalizedAlias = alias.Trim().ToLowerInvariant();
        var json = new ExchangeRateProviderConfiguration(settings).ToJson();

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var rowWriter = await CreateRowWriterAsync(targetStoreId, cancellationToken);

        async Task<bool> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var saved = await ProviderRowWriter.WriteAsync(scope, async db =>
            {
                var allSettings = await db.ProviderConfigurations
                    .OfType<ExchangeRateProviderSetting>()
                    .Where(s => s.StoreId == targetStoreId)
                    .ToListAsync(cancellationToken);

                var existing = allSettings.FirstOrDefault(s =>
                    string.Equals(s.ProviderKey, normalizedAlias, StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    var inheritedGlobal = targetStoreId.HasValue
                        ? await db.ProviderConfigurations
                            .OfType<ExchangeRateProviderSetting>()
                            .AsNoTracking()
                            .FirstOrDefaultAsync(s => s.StoreId == null && s.ProviderKey == normalizedAlias, cancellationToken)
                        : null;
                    var added = new ExchangeRateProviderSetting
                    {
                        StoreId = targetStoreId,
                        ProviderKey = normalizedAlias,
                        IsEnabled = inheritedGlobal?.IsEnabled ?? false,
                        CreateDate = DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    };
                    rowWriter.SetSettings(added, json, isNewRow: true);
                    db.ProviderConfigurations.Add(added);
                }
                else
                {
                    rowWriter.SetSettings(existing, json, isNewRow: false);
                    existing.UpdateDate = DateTime.UtcNow;
                }

                await ProviderRowWriter.SaveAsync(db, cancellationToken);
                return true;
            });
            scope.Complete();
            return saved;
        }

        bool success;
        try
        {
            success = await PersistAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Concurrent write detected when saving exchange rate provider settings for '{Alias}'. Retrying.", normalizedAlias);
            success = await PersistAsync();
        }

        if (success)
        {
            await RefreshCacheAsync(targetStoreId, cancellationToken);
        }

        return success;
    }

    private Task<ProviderRowWriter> CreateRowWriterAsync(Guid? targetStoreId, CancellationToken cancellationToken) =>
        ProviderRowWriter.CreateAsync(
            targetStoreId,
            async () => (await GetProvidersAsync(cancellationToken)).Select(p =>
                (p.Metadata.Alias, ProviderCredentialResolver.IsBuiltIn(p.Provider), (Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>>)p.Provider.GetConfigurationFieldsAsync)),
            ProtectSettingsJson,
            UnprotectSettingsJson,
            cancellationToken);

    private string ProtectSettingsJson(string settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return settingsJson;
        }

        return _settingsProtector.Protect(settingsJson);
    }

    private string UnprotectSettingsJson(string settingsJson)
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
            logger.LogError(ex, "Failed to decrypt exchange rate provider settings payload.");
            throw;
        }
    }

    public void RefreshCache()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        EvictAndRetireSlots(storeId: null);
    }

    public async Task RefreshCacheAsync(Guid? storeId = null, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        try
        {
            await _cacheLock.WaitAsync(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            EvictAndRetireSlots(storeId);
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

    private void RetireSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredExchangeRateProvider> slot)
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

    private void DisposeSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredExchangeRateProvider> slot)
    {
        DisposeProviderList(slot.Providers);
        slot.ServiceScope.Dispose();
    }

    private void DisposeProviderList(IReadOnlyCollection<RegisteredExchangeRateProvider>? providers)
    {
        if (providers == null) return;

        foreach (var registered in providers)
        {
            DisposeProvider(registered.Provider, registered.Metadata.Alias);
        }
    }

    private void DisposeProvider(IExchangeRateProvider provider, string? providerAlias)
    {
        if (provider is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error disposing exchange rate provider {ProviderAlias}", providerAlias);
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
}
