using Merchello.Core.Data;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Shared.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Tax.Providers;

public class TaxProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IProviderSettingsProtector providerSettingsProtector,
    ILogger<TaxProviderManager> logger) : ITaxProviderManager, IDisposable
{
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private volatile IReadOnlyCollection<RegisteredTaxProvider>? _cachedProviders;
    private IServiceScope? _providerScope;
    private int _disposed;

    public async Task<IReadOnlyCollection<RegisteredTaxProvider>> GetProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var cached = _cachedProviders;
        if (cached != null)
        {
            return cached;
        }

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            cached = _cachedProviders;
            if (cached != null)
            {
                return cached;
            }

            var newScope = serviceScopeFactory.CreateScope();
            List<RegisteredTaxProvider> registeredProviders = [];
            try
            {
                var providerInstances = extensionManager.GetInstances<ITaxProvider>(
                        predicate: null,
                        useCaching: true,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<ITaxProvider>()
                    .ToList();

                List<TaxProviderSetting> settings;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    settings = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<TaxProviderSetting>()
                            .AsNoTracking()
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                }

                HashSet<string> aliases = new(StringComparer.OrdinalIgnoreCase);

                foreach (var provider in providerInstances)
                {
                    var metadata = provider.Metadata;
                    if (string.IsNullOrWhiteSpace(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Tax provider {ProviderType} has an empty alias and will be ignored.",
                            provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    if (!aliases.Add(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Duplicate tax provider alias '{Alias}' detected. Provider {ProviderType} will be skipped.",
                            metadata.Alias,
                            provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    var setting = settings.FirstOrDefault(s =>
                        string.Equals(s.ProviderKey, metadata.Alias, StringComparison.OrdinalIgnoreCase));

                    try
                    {
                        TaxProviderConfiguration? configuration = null;
                        if (setting != null && !string.IsNullOrWhiteSpace(setting.SettingsJson))
                        {
                            var settingsJson = DecryptSettingsJson(setting.SettingsJson);
                            configuration = new TaxProviderConfiguration(settingsJson);
                        }

                        await provider.ConfigureAsync(configuration, cancellationToken);
                        registeredProviders.Add(new RegisteredTaxProvider(provider, setting, configuration));
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to configure tax provider '{Alias}'. Provider will be skipped.",
                            metadata.Alias);
                        DisposeProvider(provider, metadata.Alias);
                    }
                }

                _providerScope?.Dispose();
                _providerScope = newScope;
                _cachedProviders = registeredProviders;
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

    public async Task<RegisteredTaxProvider?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default)
    {
        var providers = await GetProvidersAsync(cancellationToken);
        var active = providers.FirstOrDefault(p => p.IsActive);
        if (active != null)
        {
            return active;
        }

        var defaultProvider = providers
            .OrderBy(p => !string.Equals(p.Metadata.Alias, "manual", StringComparison.OrdinalIgnoreCase))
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

        RefreshCache();
        providers = await GetProvidersAsync(cancellationToken);
        return providers.FirstOrDefault(p => p.IsActive)
               ?? providers.FirstOrDefault(p =>
                   string.Equals(p.Metadata.Alias, defaultProvider.Metadata.Alias, StringComparison.OrdinalIgnoreCase));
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

        async Task<bool> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var saved = await scope.ExecuteWithContextAsync(async db =>
            {
                var allSettings = await db.ProviderConfigurations
                    .OfType<TaxProviderSetting>()
                    .ToListAsync(cancellationToken);

                foreach (var setting in allSettings.Where(s => s.IsEnabled))
                {
                    setting.IsEnabled = false;
                    setting.UpdateDate = DateTime.UtcNow;
                }

                var target = allSettings.FirstOrDefault(s =>
                    string.Equals(s.ProviderKey, normalizedAlias, StringComparison.OrdinalIgnoreCase));

                if (target == null)
                {
                    target = new TaxProviderSetting
                    {
                        ProviderKey = normalizedAlias,
                        IsEnabled = true,
                        CreateDate = DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    };
                    db.ProviderConfigurations.Add(target);
                }
                else
                {
                    target.IsEnabled = true;
                    target.UpdateDate = DateTime.UtcNow;
                }

                await db.SaveChangesAsync(cancellationToken);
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
            logger.LogWarning(ex, "Concurrent write detected when activating tax provider '{Alias}'. Retrying.", normalizedAlias);
            success = await PersistAsync();
        }

        if (success)
        {
            RefreshCache();
        }

        return success;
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
        var json = new TaxProviderConfiguration(settings).ToJson();
        var protectedJson = _settingsProtector.Protect(json);

        async Task<bool> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var saved = await scope.ExecuteWithContextAsync(async db =>
            {
                var allSettings = await db.ProviderConfigurations
                    .OfType<TaxProviderSetting>()
                    .ToListAsync(cancellationToken);

                var existing = allSettings.FirstOrDefault(s =>
                    string.Equals(s.ProviderKey, normalizedAlias, StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    db.ProviderConfigurations.Add(new TaxProviderSetting
                    {
                        ProviderKey = normalizedAlias,
                        SettingsJson = protectedJson,
                        IsEnabled = false,
                        CreateDate = DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    });
                }
                else
                {
                    existing.SettingsJson = protectedJson;
                    existing.UpdateDate = DateTime.UtcNow;
                }

                await db.SaveChangesAsync(cancellationToken);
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
            logger.LogWarning(ex, "Concurrent write detected when saving tax provider settings for '{Alias}'. Retrying.", normalizedAlias);
            success = await PersistAsync();
        }

        if (success)
        {
            RefreshCache();
        }

        return success;
    }

    public async Task<ShippingTaxConfigurationResult> GetShippingTaxConfigurationAsync(
        string countryCode,
        string? stateCode,
        CancellationToken cancellationToken = default)
    {
        var activeProvider = await GetActiveProviderAsync(cancellationToken);
        if (activeProvider?.Provider == null)
        {
            return ShippingTaxConfigurationResult.NotTaxed();
        }

        var configuration = await activeProvider.Provider.GetShippingTaxConfigurationAsync(
            countryCode,
            stateCode,
            cancellationToken);

        return configuration ?? ShippingTaxConfigurationResult.NotTaxed();
    }

    private string DecryptSettingsJson(string settingsJson)
    {
        if (!_settingsProtector.IsProtected(settingsJson))
        {
            return settingsJson;
        }

        try
        {
            return _settingsProtector.Unprotect(settingsJson);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to decrypt tax provider settings payload.");
            throw;
        }
    }

    private void RefreshCache()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _cacheLock.Wait();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            DisposeProviders();
            _providerScope?.Dispose();
            _providerScope = null;
            _cachedProviders = null;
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

    private void DisposeProviders()
    {
        var providers = Interlocked.Exchange(ref _cachedProviders, null);
        DisposeProviderList(providers);
    }

    private void DisposeProviderList(IReadOnlyCollection<RegisteredTaxProvider>? providers)
    {
        if (providers == null)
        {
            return;
        }

        foreach (var registered in providers)
        {
            DisposeProvider(registered.Provider, registered.Metadata.Alias);
        }
    }

    private void DisposeProvider(ITaxProvider provider, string? providerAlias)
    {
        if (provider is not IDisposable disposable)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error disposing tax provider {ProviderAlias}", providerAlias);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cacheLock.Wait();
        try
        {
            DisposeProviders();
            _providerScope?.Dispose();
            _providerScope = null;
            _cachedProviders = null;
        }
        finally
        {
            _cacheLock.Release();
            _cacheLock.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
