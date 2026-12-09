using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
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
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<ISearchProvider>? _providers;
    private IServiceScope? _providerScope;
    private string _activeKey = DatabaseSearchProvider.ProviderKey;
    private Dictionary<string, Dictionary<string, string?>> _settingsByKey = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<SearchProviderInfoDto>> GetProvidersAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct);

        return _providers!
            .Select(p =>
            {
                var fields = p.GetConfigurationFields().ToList();
                var sensitiveKeys = fields
                    .Where(f => f.IsSensitive && !string.IsNullOrWhiteSpace(f.Key))
                    .Select(f => f.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var config = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                if (_settingsByKey.TryGetValue(p.Metadata.Key, out var stored))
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
                    IsActive = string.Equals(p.Metadata.Key, _activeKey, StringComparison.OrdinalIgnoreCase),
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
        await EnsureLoadedAsync(ct);
        return _providers!.FirstOrDefault(p =>
                   string.Equals(p.Metadata.Key, _activeKey, StringComparison.OrdinalIgnoreCase))
               ?? _providers!.FirstOrDefault(p =>
                   string.Equals(p.Metadata.Key, DatabaseSearchProvider.ProviderKey, StringComparison.OrdinalIgnoreCase))
               ?? _providers!.First();
    }

    public async Task<bool> SetActiveProviderAsync(string providerKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerKey))
        {
            return false;
        }

        await EnsureLoadedAsync(ct);
        var normalizedKey = providerKey.Trim();
        var match = _providers!.FirstOrDefault(p =>
            string.Equals(p.Metadata.Key, normalizedKey, StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            return false;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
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

        await _lock.WaitAsync(ct);
        try
        {
            _activeKey = match.Metadata.Key;
        }
        finally
        {
            _lock.Release();
        }

        if (cacheService != null)
        {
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

        await EnsureLoadedAsync(ct);
        var match = _providers!.FirstOrDefault(p =>
            string.Equals(p.Metadata.Key, providerKey.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match == null)
        {
            return false;
        }

        var sensitiveKeys = match.GetConfigurationFields()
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

        Dictionary<string, string?>? existingConfig;
        await _lock.WaitAsync(ct);
        try
        {
            _settingsByKey.TryGetValue(match.Metadata.Key, out existingConfig);
        }
        finally
        {
            _lock.Release();
        }
        foreach (var sensitiveKey in sensitiveKeys)
        {
            var submitted = merged.GetValueOrDefault(sensitiveKey);
            if (string.IsNullOrWhiteSpace(submitted) || ProviderSettingsMaskingHelper.IsMaskedValue(submitted))
            {
                if (existingConfig != null &&
                    existingConfig.TryGetValue(sensitiveKey, out var existingSecret) &&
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

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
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
                        IsActive = string.Equals(_activeKey, match.Metadata.Key, StringComparison.OrdinalIgnoreCase),
                        SettingsJson = protectedJson
                    });
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        await _lock.WaitAsync(ct);
        try
        {
            _settingsByKey[match.Metadata.Key] = new Dictionary<string, string?>(merged, StringComparer.OrdinalIgnoreCase);
            await match.ConfigureAsync(merged, ct);
        }
        finally
        {
            _lock.Release();
        }

        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
        }

        return true;
    }

    public void RefreshCache()
    {
        _lock.Wait();
        try
        {
            _providers = null;
            _providerScope?.Dispose();
            _providerScope = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_providers != null)
        {
            return;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_providers != null)
            {
                return;
            }

            List<SearchProviderSetting> dbSettings;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                dbSettings = await scope.ExecuteWithContextAsync(async db =>
                    await db.SearchProviderSettings.AsNoTracking().ToListAsync(ct));
                scope.Complete();
            }

            var newScope = serviceScopeFactory.CreateScope();
            var instances = extensionManager.GetInstances<ISearchProvider>(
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

            var settingsMap = new Dictionary<string, Dictionary<string, string?>>(StringComparer.OrdinalIgnoreCase);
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
                            settingsMap[row.ProviderKey] = new Dictionary<string, string?>(parsed, StringComparer.OrdinalIgnoreCase);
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
                settingsMap.TryGetValue(provider.Metadata.Key, out var cfg);
                await provider.ConfigureAsync(cfg, ct);
            }

            var activeSetting = dbSettings.FirstOrDefault(s => s.IsActive);
            _activeKey = activeSetting?.ProviderKey ?? DatabaseSearchProvider.ProviderKey;
            _settingsByKey = settingsMap;
            _providerScope = newScope;
            _providers = instances;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose()
    {
        _providerScope?.Dispose();
        _lock.Dispose();
    }
}
