using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Providers.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Search.Providers;

/// <summary>
/// Discovers <see cref="ISearchProvider"/> implementations via <see cref="ExtensionManager"/> and manages
/// single-active configuration persisted in <c>merchelloSearchProviderSettings</c> (P5.4).
/// Defaults cleanly to <see cref="DatabaseSearchProvider"/> (<c>database</c>) when no explicit setting exists.
/// </summary>
public class SearchProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<SearchProviderManager> logger,
    IProviderSettingsProtector? providerSettingsProtector = null,
    ICacheService? cacheService = null) : ISearchProviderManager, IDisposable
{
    internal const string SearchProvidersCacheTag = "search-providers";

    private sealed class ProviderSnapshot(
        IReadOnlyList<ISearchProvider> providers,
        string activeKey,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> settingsByKey,
        IServiceScope providerScope)
    {
        private int _refCount = 1;
        private volatile string _activeKey = activeKey;
        private volatile IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> _settingsByKey = settingsByKey;

        public IReadOnlyList<ISearchProvider> Providers { get; } = providers;
        public string ActiveKey { get => _activeKey; set => _activeKey = value; }
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> SettingsByKey { get => _settingsByKey; set => _settingsByKey = value; }
        public IServiceScope ProviderScope { get; } = providerScope;

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void ReleaseRef()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                DisposeSnapshot(this);
            }
        }
    }

    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly object _stateLock = new();
    private volatile ProviderSnapshot? _snapshot;
    private long _generation;
    private int _disposed;

    public async Task<IReadOnlyList<SearchProviderInfoDto>> GetProvidersAsync(CancellationToken ct = default)
    {
        var snapshot = await EnsureLoadedAsync(ct);

        return snapshot.Providers
            .Select(p =>
            {
                var fields = p.GetConfigurationFields().ToList();
                var sensitiveKeys = fields
                    .Where(f => f.IsSensitive && !string.IsNullOrWhiteSpace(f.Key))
                    .Select(f => f.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var config = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                if (snapshot.SettingsByKey.TryGetValue(p.Metadata.Key, out var stored))
                {
                    foreach (var kvp in stored)
                    {
                        config[kvp.Key] = sensitiveKeys.Contains(kvp.Key) && !string.IsNullOrEmpty(kvp.Value)
                            ? ProviderSettingsMaskingHelper.SensitiveMask
                            : kvp.Value;
                    }
                }

                return new SearchProviderInfoDto
                {
                    Key = p.Metadata.Key,
                    DisplayName = p.Metadata.DisplayName,
                    Description = p.Metadata.Description,
                    Icon = p.Metadata.Icon,
                    IsActive = string.Equals(p.Metadata.Key, snapshot.ActiveKey, StringComparison.OrdinalIgnoreCase),
                    SupportsFacets = p.Metadata.SupportsFacets,
                    SupportsSuggestions = p.Metadata.SupportsSuggestions,
                    SupportsIncrementalIndexing = p.Metadata.SupportsIncrementalIndexing,
                    ConfigurationFields = fields,
                    Configuration = config
                };
            })
            .ToList();
    }

    public async Task<ISearchProvider> GetActiveProviderAsync(CancellationToken ct = default)
    {
        var snapshot = await EnsureLoadedAsync(ct);
        return SelectActiveProvider(snapshot);
    }

    public async Task<SearchProviderLease> AcquireActiveProviderLeaseAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await EnsureLoadedAsync(ct);
            if (snapshot.TryAddRef())
            {
                return new SearchProviderLease(SelectActiveProvider(snapshot), snapshot.ReleaseRef);
            }
        }
    }

    private static ISearchProvider SelectActiveProvider(ProviderSnapshot snapshot) =>
        snapshot.Providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Key, snapshot.ActiveKey, StringComparison.OrdinalIgnoreCase))
        ?? snapshot.Providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Key, DatabaseSearchProvider.ProviderKey, StringComparison.OrdinalIgnoreCase))
        ?? snapshot.Providers[0];

    public async Task<bool> SetActiveProviderAsync(string providerKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerKey))
        {
            return false;
        }

        var snapshot = await EnsureLoadedAsync(ct);
        var normalizedKey = providerKey.Trim();
        var match = snapshot.Providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Key, normalizedKey, StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            return false;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var all = await db.SearchProviderSettings.ToListAsync(ct);
                foreach (var s in all)
                {
                    s.IsActive = false;
                    s.DateUpdated = DateTime.UtcNow;
                }

                var existing = all.FirstOrDefault(s =>
                    string.Equals(s.ProviderKey, match.Metadata.Key, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.IsActive = true;
                    existing.DateUpdated = DateTime.UtcNow;
                }
                else
                {
                    db.SearchProviderSettings.Add(new SearchProviderSetting
                    {
                        ProviderKey = match.Metadata.Key,
                        IsActive = true
                    });
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        lock (_stateLock)
        {
            var current = _snapshot;
            if (current != null)
            {
                current.ActiveKey = match.Metadata.Key;
            }
        }

        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(SearchProvidersCacheTag, ct);
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
        }

        return true;
    }

    public async Task<bool> SaveProviderSettingsAsync(
        string providerKey,
        Dictionary<string, string?> configuration,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerKey))
        {
            return false;
        }

        var snapshot = await EnsureLoadedAsync(ct);
        var match = snapshot.Providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Key, providerKey.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            return false;
        }

        var fields = match.GetConfigurationFields();
        var sensitiveKeys = fields
            .Where(f => f.IsSensitive && !string.IsNullOrWhiteSpace(f.Key))
            .Select(f => f.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (configuration != null)
        {
            foreach (var kvp in configuration)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        snapshot.SettingsByKey.TryGetValue(match.Metadata.Key, out var existingConfig);

        // Stored secrets must never be re-attached to a changed endpoint: when the target changes, every stored
        // secret must be re-entered (a masked or blank secret field is refused rather than silently dropped).
        var submittedValues = ToStringValues(merged);
        var existingValues = existingConfig != null ? ToStringValues(existingConfig) : null;
        var targetChanged = ProviderSettingsMaskingHelper.HasConnectionTargetChanged(
            submittedValues,
            existingValues,
            fields.Where(f => string.Equals(f.FieldType, "url", StringComparison.OrdinalIgnoreCase)).Select(f => f.Key));
        if (targetChanged &&
            (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(submittedValues, sensitiveKeys) ||
             ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(submittedValues, existingValues, sensitiveKeys)))
        {
            logger.LogWarning(
                "Refused to save settings for search provider {ProviderKey}: credentials must be re-entered when changing the provider target host or endpoint URL.",
                match.Metadata.Key);
            return false;
        }

        var secretSource = targetChanged ? null : existingConfig;
        foreach (var sensitiveKey in sensitiveKeys)
        {
            var submitted = merged.GetValueOrDefault(sensitiveKey);
            if (string.IsNullOrWhiteSpace(submitted) || ProviderSettingsMaskingHelper.IsMaskedValue(submitted))
            {
                if (secretSource != null &&
                    secretSource.TryGetValue(sensitiveKey, out var existingSecret) &&
                    !string.IsNullOrEmpty(existingSecret))
                {
                    merged[sensitiveKey] = existingSecret;
                }
                else
                {
                    merged.Remove(sensitiveKey);
                }
            }
        }

        var json = JsonSerializer.Serialize(merged);
        var protectedJson = _settingsProtector.Protect(json);
        var isCurrentlyActive = string.Equals(snapshot.ActiveKey, match.Metadata.Key, StringComparison.OrdinalIgnoreCase);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var existing = await db.SearchProviderSettings
                    .FirstOrDefaultAsync(s => s.ProviderKey == match.Metadata.Key, ct);
                if (existing != null)
                {
                    existing.SettingsJson = protectedJson;
                    existing.DateUpdated = DateTime.UtcNow;
                }
                else
                {
                    db.SearchProviderSettings.Add(new SearchProviderSetting
                    {
                        ProviderKey = match.Metadata.Key,
                        IsActive = isCurrentlyActive,
                        SettingsJson = protectedJson
                    });
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        // Hold a lease while reconfiguring in-place (when no distributed cache invalidator tears down the snapshot)
        // so RefreshCache cannot dispose match mid-ConfigureAsync, and never await provider I/O inside _lock.
        if (cacheService == null && snapshot.TryAddRef())
        {
            try
            {
                await match.ConfigureAsync(merged, ct);
            }
            finally
            {
                snapshot.ReleaseRef();
            }
        }

        lock (_stateLock)
        {
            var current = _snapshot;
            if (current != null)
            {
                var updatedSettings = new Dictionary<string, IReadOnlyDictionary<string, string?>>(
                    current.SettingsByKey,
                    StringComparer.OrdinalIgnoreCase)
                {
                    [match.Metadata.Key] = new Dictionary<string, string?>(merged, StringComparer.OrdinalIgnoreCase)
                };

                current.SettingsByKey = updatedSettings;
            }
        }

        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(SearchProvidersCacheTag, ct);
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
        }

        return true;
    }

    private static Dictionary<string, string> ToStringValues(IEnumerable<KeyValuePair<string, string?>> values)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in values)
        {
            result[kvp.Key] = kvp.Value ?? string.Empty;
        }

        return result;
    }

    public void RefreshCache()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ProviderSnapshot? previous;
        lock (_stateLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            _generation++;
            previous = _snapshot;
            _snapshot = null;
        }

        previous?.ReleaseRef();
    }

    private async Task<ProviderSnapshot> EnsureLoadedAsync(CancellationToken ct)
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            var current = _snapshot;
            if (current != null)
            {
                return current;
            }

            long startGeneration;
            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (_snapshot != null)
                {
                    return _snapshot;
                }

                startGeneration = _generation;
            }

            // Build candidate snapshot (DB + provider ConfigureAsync I/O) completely outside _stateLock
            // so RefreshCache() and Dispose() never block on external provider initialization latency.
            var candidate = await BuildSnapshotAsync(ct);

            ProviderSnapshot? winner = null;
            var disposedWhileLoading = false;
            var installed = false;
            lock (_stateLock)
            {
                if (_disposed != 0)
                {
                    disposedWhileLoading = true;
                }
                else if (_snapshot != null)
                {
                    winner = _snapshot;
                }
                else if (_generation == startGeneration)
                {
                    _snapshot = candidate;
                    installed = true;
                }
            }

            if (installed)
            {
                return candidate;
            }

            candidate.ReleaseRef();

            if (disposedWhileLoading)
            {
                throw new ObjectDisposedException(nameof(SearchProviderManager));
            }

            if (winner != null)
            {
                return winner;
            }
        }
    }

    private async Task<ProviderSnapshot> BuildSnapshotAsync(CancellationToken ct)
    {
        List<SearchProviderSetting> dbSettings;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            dbSettings = await scope.ExecuteWithContextAsync(async db =>
                await db.SearchProviderSettings.AsNoTracking().ToListAsync(ct));
            scope.Complete();
        }

        IServiceScope? newScope = null;
        List<ISearchProvider>? instances = null;
        try
        {
            newScope = serviceScopeFactory.CreateScope();
            instances = extensionManager.GetInstances<ISearchProvider>(
                    predicate: null,
                    useCaching: true,
                    serviceProvider: newScope.ServiceProvider)
                .Where(p => p != null)
                .Cast<ISearchProvider>()
                .DistinctBy(p => p.Metadata.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Ensure built-in providers are always available even if assembly discovery wasn't explicitly seeded in unit tests
            if (!instances.Any(p => string.Equals(p.Metadata.Key, DatabaseSearchProvider.ProviderKey, StringComparison.OrdinalIgnoreCase)))
            {
                instances.Insert(0, new DatabaseSearchProvider(efCoreScopeProvider));
            }
            if (!instances.Any(p => string.Equals(p.Metadata.Key, LuceneSearchProvider.ProviderKey, StringComparison.OrdinalIgnoreCase)))
            {
                instances.Add(new LuceneSearchProvider(efCoreScopeProvider));
            }

            var settingsMap = new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.OrdinalIgnoreCase);
            var mutableSettingsMap = new Dictionary<string, Dictionary<string, string?>>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in dbSettings)
            {
                if (!string.IsNullOrWhiteSpace(row.SettingsJson))
                {
                    try
                    {
                        var plaintext = _settingsProtector.IsProtected(row.SettingsJson)
                            ? _settingsProtector.Unprotect(row.SettingsJson)
                            : row.SettingsJson;
                        var parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(plaintext);
                        if (parsed != null)
                        {
                            var copied = new Dictionary<string, string?>(parsed, StringComparer.OrdinalIgnoreCase);
                            mutableSettingsMap[row.ProviderKey] = copied;
                            settingsMap[row.ProviderKey] = copied;
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to deserialize settings JSON for search provider {ProviderKey}", row.ProviderKey);
                    }
                }
            }

            foreach (var provider in instances)
            {
                mutableSettingsMap.TryGetValue(provider.Metadata.Key, out var cfg);
                await provider.ConfigureAsync(cfg, ct);
            }

            var activeSetting = dbSettings.FirstOrDefault(s => s.IsActive);
            var activeKey = activeSetting?.ProviderKey ?? DatabaseSearchProvider.ProviderKey;
            return new ProviderSnapshot(instances.AsReadOnly(), activeKey, settingsMap, newScope);
        }
        catch
        {
            DisposeProviders(instances);
            newScope?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ProviderSnapshot? previous;
        lock (_stateLock)
        {
            _generation++;
            previous = _snapshot;
            _snapshot = null;
        }

        previous?.ReleaseRef();
    }

    private static void DisposeSnapshot(ProviderSnapshot? snapshot)
    {
        if (snapshot == null)
        {
            return;
        }

        DisposeProviders(snapshot.Providers);
        snapshot.ProviderScope.Dispose();
    }

    private static void DisposeProviders(IEnumerable<ISearchProvider>? providers)
    {
        if (providers == null)
        {
            return;
        }

        foreach (var provider in providers)
        {
            if (provider is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch
                {
                    // Best-effort cleanup of replaced provider instances
                }
            }
        }
    }
}
