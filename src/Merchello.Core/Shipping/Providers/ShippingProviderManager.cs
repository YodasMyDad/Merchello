using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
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
    ICacheService? cacheService = null) : IShippingProviderManager, IDisposable
{
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private volatile IReadOnlyCollection<RegisteredShippingProvider>? _cachedProviders;
    private IServiceScope? _providerScope;
    private int _disposed;

    public async Task<IReadOnlyCollection<RegisteredShippingProvider>> GetProvidersAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // Fast path - volatile read ensures we see latest value
        var cached = _cachedProviders;
        if (cached != null)
        {
            return cached;
        }

        // Thread-safe initialization using semaphore
        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            // Double-check after acquiring lock
            cached = _cachedProviders;
            if (cached != null)
            {
                return cached;
            }

            // Create a scope that lives as long as the cached providers
            var newScope = serviceScopeFactory.CreateScope();
            List<RegisteredShippingProvider> registeredProviders = [];
            try
            {
                var providerInstances = extensionManager.GetInstances<IShippingProvider>(
                        predicate: null,
                        useCaching: true,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<IShippingProvider>()
                    .ToList();

                List<ShippingProviderConfiguration> configurations;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    configurations = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<ShippingProviderConfiguration>()
                            .AsNoTracking()
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                }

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

                    var configuration = configurations.FirstOrDefault(cfg =>
                        string.Equals(cfg.ProviderKey, metadata.Key, StringComparison.OrdinalIgnoreCase));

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
                        logger.LogError(ex, "Failed to configure shipping provider {ProviderKey}. Provider will be skipped.", metadata.Key);
                        DisposeProvider(provider, metadata.Key);
                        continue;
                    }

                    registeredProviders.Add(new RegisteredShippingProvider(provider, configuration));
                }

                _providerScope?.Dispose();
                _providerScope = newScope;

                // Thread-safe assignment - volatile write ensures visibility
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
        var plaintextSettings = UnprotectSettingsJson(configuration.SettingsJson);
        var protectedSettings = ProtectSettingsJson(plaintextSettings);

        async Task<ShippingProviderConfiguration> PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();

            var saved = await scope.ExecuteWithContextAsync(async db =>
            {
                var allConfigs = await db.ProviderConfigurations
                    .OfType<ShippingProviderConfiguration>()
                    .ToListAsync(cancellationToken);

                var existing = allConfigs.FirstOrDefault(c => c.Id == configuration.Id)
                    ?? allConfigs.FirstOrDefault(c =>
                        string.Equals(c.ProviderKey, normalizedKey, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.DisplayName = configuration.DisplayName;
                    existing.IsEnabled = configuration.IsEnabled;
                    existing.SettingsJson = protectedSettings;
                    existing.SortOrder = configuration.SortOrder;
                    existing.UpdateDate = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                    return existing;
                }

                var entityToAdd = new ShippingProviderConfiguration
                {
                    Id = configuration.Id,
                    ProviderKey = normalizedKey,
                    DisplayName = configuration.DisplayName,
                    IsEnabled = configuration.IsEnabled,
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

        ClearCache();
        await InvalidateShippingQuotesCacheAsync(cancellationToken);

        return new ShippingProviderConfiguration
        {
            Id = result.Id,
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
        bool success;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await scope.ExecuteWithContextAsync(async db =>
            {
                var config = await db.ProviderConfigurations
                    .OfType<ShippingProviderConfiguration>()
                    .FirstOrDefaultAsync(c => c.Id == configurationId, cancellationToken);

                if (config == null)
                {
                    return false;
                }

                config.IsEnabled = enabled;
                config.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            scope.Complete();
        }

        ClearCache();
        if (success)
        {
            await InvalidateShippingQuotesCacheAsync(cancellationToken);
        }

        return success;
    }

    public async Task<CrudResult<bool>> UpdateSortOrderAsync(IEnumerable<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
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
                success = await scope.ExecuteWithContextAsync<bool>(async db =>
                {
                    var configurations = await db.ProviderConfigurations
                        .OfType<ShippingProviderConfiguration>()
                        .Where(c => idList.Contains(c.Id))
                        .ToListAsync(cancellationToken);

                    if (configurations.Count == 0)
                    {
                        result.AddErrorMessage("No matching shipping provider configurations were found for reordering.");
                        return false;
                    }

                    for (var i = 0; i < idList.Count; i++)
                    {
                        var config = configurations.FirstOrDefault(c => c.Id == idList[i]);
                        if (config != null)
                        {
                            config.SortOrder = i;
                            config.UpdateDate = DateTime.UtcNow;
                        }
                    }

                    await db.SaveChangesAsync(cancellationToken);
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

            ClearCache();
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
        bool success;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await scope.ExecuteWithContextAsync(async db =>
            {
                var config = await db.ProviderConfigurations
                    .OfType<ShippingProviderConfiguration>()
                    .FirstOrDefaultAsync(c => c.Id == configurationId, cancellationToken);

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

        ClearCache();
        if (success)
        {
            await InvalidateShippingQuotesCacheAsync(cancellationToken);
        }

        return success;
    }

    private async Task InvalidateShippingQuotesCacheAsync(CancellationToken cancellationToken)
    {
        if (cacheService == null)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to invalidate cached shipping quotes after provider configuration change.");
        }
    }

    public void ClearCache()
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
        var providers = Interlocked.Exchange(ref _cachedProviders, null);
        DisposeProviderList(providers);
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
