using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Shared.Reflection;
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
    ILogger<SearchProviderManager> logger) : ISearchProviderManager, IDisposable
{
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
                var config = _settingsByKey.TryGetValue(p.Metadata.Key, out var c)
                    ? new Dictionary<string, string?>(c, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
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
                    ConfigurationFields = p.GetConfigurationFields().ToList(),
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

        _activeKey = match.Metadata.Key;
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

        var json = JsonSerializer.Serialize(configuration);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                var existing = await db.SearchProviderSettings
                    .FirstOrDefaultAsync(s => s.ProviderKey == match.Metadata.Key, ct);
                if (existing != null)
                {
                    existing.SettingsJson = json;
                    existing.DateUpdated = DateTime.UtcNow;
                }
                else
                {
                    db.SearchProviderSettings.Add(new SearchProviderSetting
                    {
                        ProviderKey = match.Metadata.Key,
                        IsActive = string.Equals(_activeKey, match.Metadata.Key, StringComparison.OrdinalIgnoreCase),
                        SettingsJson = json
                    });
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        _settingsByKey[match.Metadata.Key] = new Dictionary<string, string?>(configuration, StringComparer.OrdinalIgnoreCase);
        await match.ConfigureAsync(configuration, ct);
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
                    useCaching: false,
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
                        var parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(row.SettingsJson);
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
