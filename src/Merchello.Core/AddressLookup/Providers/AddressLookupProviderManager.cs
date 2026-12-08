using Merchello.Core.AddressLookup.Models;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.Data;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.AddressLookup.Providers;

public class AddressLookupProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<AddressLookupProviderManager> logger,
    IProviderSettingsProtector? providerSettingsProtector = null) : IAddressLookupProviderManager, IDisposable
{
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private volatile IReadOnlyCollection<RegisteredAddressLookupProvider>? _cachedProviders;
    private IServiceScope? _providerScope;
    private int _disposed;

    public async Task<IReadOnlyCollection<RegisteredAddressLookupProvider>> GetProvidersAsync(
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
            List<RegisteredAddressLookupProvider> registeredProviders = [];
            try
            {
                var providerInstances = extensionManager.GetInstances<IAddressLookupProvider>(
                        predicate: null,
                        useCaching: true,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<IAddressLookupProvider>()
                    .ToList();

                List<AddressLookupProviderSetting> settings;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    settings = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<AddressLookupProviderSetting>()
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
                            "Address lookup provider {ProviderType} has an empty alias and will be ignored.",
                            provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    if (!aliases.Add(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Duplicate address lookup provider alias '{Alias}' detected. Provider {ProviderType} will be skipped.",
                            metadata.Alias, provider.GetType().FullName);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    var setting = settings.FirstOrDefault(s =>
                        string.Equals(s.ProviderKey, metadata.Alias, StringComparison.OrdinalIgnoreCase));

                    try
                    {
                        AddressLookupProviderConfiguration? configuration = null;
                        if (setting != null && !string.IsNullOrWhiteSpace(setting.SettingsJson))
                        {
                            var decryptedJson = UnprotectSettingsJson(setting.SettingsJson);
                            setting.SettingsJson = decryptedJson;
                            configuration = new AddressLookupProviderConfiguration(decryptedJson);
                        }

                        await provider.ConfigureAsync(configuration, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to configure address lookup provider '{Alias}'. Provider will be skipped.",
                            metadata.Alias);
                        DisposeProvider(provider, metadata.Alias);
                        continue;
                    }

                    registeredProviders.Add(new RegisteredAddressLookupProvider(provider, setting));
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

    public async Task<RegisteredAddressLookupProvider?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default)
    {
        var providers = await GetProvidersAsync(cancellationToken);
        return providers.FirstOrDefault(p => p.IsActive);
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
                    .OfType<AddressLookupProviderSetting>()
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
                    target = new AddressLookupProviderSetting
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
            logger.LogWarning(ex, "Concurrent write detected when activating address lookup provider '{Alias}'. Retrying.", normalizedAlias);
            success = await PersistAsync();
        }

        if (success)
        {
            RefreshCache();
        }

        return success;
    }

    public async Task<bool> DeactivateAllProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        bool success;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await scope.ExecuteWithContextAsync(async db =>
            {
                var settings = await db.ProviderConfigurations
                    .OfType<AddressLookupProviderSetting>()
                    .Where(s => s.IsEnabled)
                    .ToListAsync(cancellationToken);

                if (settings.Count == 0)
                {
                    return true;
                }

                foreach (var setting in settings)
                {
                    setting.IsEnabled = false;
                    setting.UpdateDate = DateTime.UtcNow;
                }

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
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
        var json = new AddressLookupProviderConfiguration(settings).ToJson();
        var protectedJson = ProtectSettingsJson(json);

        async Task<bool> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var saved = await scope.ExecuteWithContextAsync(async db =>
            {
                var allSettings = await db.ProviderConfigurations
                    .OfType<AddressLookupProviderSetting>()
                    .ToListAsync(cancellationToken);

                var existing = allSettings.FirstOrDefault(s =>
                    string.Equals(s.ProviderKey, normalizedAlias, StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    db.ProviderConfigurations.Add(new AddressLookupProviderSetting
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
            logger.LogWarning(ex, "Concurrent write detected when saving address lookup provider settings for '{Alias}'. Retrying.", normalizedAlias);
            success = await PersistAsync();
        }

        if (success)
        {
            RefreshCache();
        }

        return success;
    }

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
            logger.LogError(ex, "Failed to decrypt address lookup provider settings payload.");
            throw;
        }
    }

    private void RefreshCache()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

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
            if (Volatile.Read(ref _disposed) != 0) return;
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

    private void DisposeProviderList(IReadOnlyCollection<RegisteredAddressLookupProvider>? providers)
    {
        if (providers == null) return;

        foreach (var registered in providers)
        {
            DisposeProvider(registered.Provider, registered.Metadata.Alias);
        }
    }

    private void DisposeProvider(IAddressLookupProvider provider, string? providerAlias)
    {
        if (provider is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error disposing address lookup provider {ProviderAlias}", providerAlias);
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
