using System.Collections.Concurrent;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Providers;

/// <summary>
/// Discovers and configures payment provider implementations.
/// </summary>
public class PaymentProviderManager(
    ExtensionManager extensionManager,
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<PaymentProviderManager> logger,
    IProviderSettingsProtector? providerSettingsProtector = null,
    IStoreContext? storeContext = null) : IPaymentProviderManager, IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan RetiredSlotGracePeriod = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ProviderStoreScopeHelper.CacheSlot<RegisteredPaymentProvider>> _storeCaches = new();
    private readonly ConcurrentQueue<(ProviderStoreScopeHelper.CacheSlot<RegisteredPaymentProvider> Slot, DateTime RetiredAtUtc)> _retiredSlots = new();
    private long _cacheVersion;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<RegisteredPaymentProvider>> GetAvailableProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var cacheKey = ProviderStoreScopeHelper.ResolveCacheKey(storeContext);

        // Fast path - per-store isolated cache lookup
        if (_storeCaches.TryGetValue(cacheKey, out var cachedSlot))
        {
            return cachedSlot.Providers;
        }

        // Thread-safe initialization using semaphore
        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_storeCaches.TryGetValue(cacheKey, out cachedSlot))
            {
                return cachedSlot.Providers;
            }

            DrainExpiredRetiredSlots();
            var versionBeforeLoad = Volatile.Read(ref _cacheVersion);
            var newScope = serviceScopeFactory.CreateScope();
            List<RegisteredPaymentProvider> registeredProviders = [];
            try
            {
                // Load global + store-specific settings from database
                List<PaymentProviderSetting> settings;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    settings = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProviderConfigurations
                            .OfType<PaymentProviderSetting>()
                            .AsNoTracking()
                            .Where(s => s.StoreId == null || (cacheKey != Guid.Empty && s.StoreId == cacheKey))
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                }

                // Discover fresh isolated provider implementations
                var providerInstances = extensionManager.GetInstances<IPaymentProvider>(
                        predicate: null,
                        useCaching: cacheKey == Guid.Empty,
                        serviceProvider: newScope.ServiceProvider)
                    .Where(p => p != null)
                    .Cast<IPaymentProvider>()
                    .ToList();

                HashSet<string> aliases = new(StringComparer.OrdinalIgnoreCase);

                foreach (var provider in providerInstances)
                {
                    var metadata = provider.Metadata;
                    if (string.IsNullOrWhiteSpace(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Payment provider {ProviderType} has an empty alias and will be ignored.",
                            provider.GetType().FullName);
                        continue;
                    }

                    if (!aliases.Add(metadata.Alias))
                    {
                        logger.LogWarning(
                            "Duplicate payment provider alias '{Alias}' detected. Provider {ProviderType} will be skipped.",
                            metadata.Alias, provider.GetType().FullName);
                        continue;
                    }

                    // Store override wins over global default
                    var setting = ProviderStoreScopeHelper.SelectEffectiveSetting(settings, metadata.Alias, cacheKey);

                    try
                    {
                        PaymentProviderConfiguration? configuration = null;
                        if (setting != null)
                        {
                            var unprotectedJson = UnprotectSettingsJson(setting.Configuration, metadata.Alias);
                            setting.Configuration = unprotectedJson;
                            configuration = new PaymentProviderConfiguration(unprotectedJson, setting.IsTestMode);
                        }

                        await provider.ConfigureAsync(configuration, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to configure payment provider '{Alias}'. Falling back to unconfigured state so credentials can be repaired.",
                            metadata.Alias);

                        try
                        {
                            await provider.ConfigureAsync(null, cancellationToken);
                        }
                        catch (Exception resetEx)
                        {
                            logger.LogWarning(
                                resetEx,
                                "Failed to reset payment provider '{Alias}' after configuration error.",
                                metadata.Alias);
                        }
                    }

                    registeredProviders.Add(new RegisteredPaymentProvider(provider, setting));
                }

                var newSlot = new ProviderStoreScopeHelper.CacheSlot<RegisteredPaymentProvider>(registeredProviders, newScope);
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
                newScope.Dispose();
                throw;
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<RegisteredPaymentProvider>> GetEnabledProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        var providers = await GetAvailableProvidersAsync(cancellationToken);
        return providers
            .Where(p => p.IsEnabled)
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.DisplayName)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<RegisteredPaymentProvider?> GetProviderAsync(
        string alias,
        bool requireEnabled = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        var providers = await GetAvailableProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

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

    /// <inheritdoc />
    public async Task<IEnumerable<PaymentProviderSetting>> GetProviderSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        var cacheKey = ProviderStoreScopeHelper.ResolveCacheKey(storeContext);

        using var scope = efCoreScopeProvider.CreateScope();
        var rawSettings = await scope.ExecuteWithContextAsync(async db =>
            await db.ProviderConfigurations
                .OfType<PaymentProviderSetting>()
                .AsNoTracking()
                .Where(s => s.StoreId == null || (cacheKey != Guid.Empty && s.StoreId == cacheKey))
                .OrderBy(s => s.SortOrder)
                .ToListAsync(cancellationToken));
        scope.Complete();

        var effectiveSettings = rawSettings
            .GroupBy(s => s.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => ProviderStoreScopeHelper.SelectEffectiveSetting(g.ToList(), g.Key, cacheKey))
            .Where(s => s != null)
            .Cast<PaymentProviderSetting>()
            .OrderBy(s => s.SortOrder)
            .ToList();

        foreach (var setting in effectiveSettings)
        {
            setting.Configuration = TryUnprotectSettingsJson(
                setting.Configuration,
                setting.ProviderAlias,
                out var decryptionFailed);
            setting.HasUnreadableConfiguration = decryptionFailed;
        }

        return effectiveSettings;
    }

    /// <inheritdoc />
    public async Task<PaymentProviderSetting?> GetProviderSettingAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = ProviderStoreScopeHelper.ResolveCacheKey(storeContext);

        using var scope = efCoreScopeProvider.CreateScope();
        var setting = await scope.ExecuteWithContextAsync(async db =>
            await db.ProviderConfigurations
                .OfType<PaymentProviderSetting>()
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken));
        scope.Complete();

        if (setting == null)
        {
            return null;
        }

        // Prevent cross-store credential disclosure
        if (setting.StoreId.HasValue && (cacheKey == Guid.Empty || setting.StoreId.Value != cacheKey))
        {
            return null;
        }

        setting.Configuration = TryUnprotectSettingsJson(
            setting.Configuration,
            setting.ProviderAlias,
            out var decryptionFailed);
        setting.HasUnreadableConfiguration = decryptionFailed;
        return setting;
    }

    /// <inheritdoc />
    public async Task<CrudResult<PaymentProviderSetting>> SaveProviderSettingAsync(
        PaymentProviderSetting setting,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<PaymentProviderSetting>();

        // Validate the provider alias exists
        var providers = await GetAvailableProvidersAsync(cancellationToken);
        var providerExists = providers.Any(p =>
            string.Equals(p.Metadata.Alias, setting.ProviderAlias, StringComparison.OrdinalIgnoreCase));

        if (!providerExists)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment provider with alias '{setting.ProviderAlias}' was not found.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var plaintextConfiguration = setting.Configuration;
        var modeKeyValidationError = ValidateTestModeKeyConsistency(
            setting.ProviderAlias,
            setting.IsTestMode,
            plaintextConfiguration);
        if (modeKeyValidationError != null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = modeKeyValidationError,
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var preserveExistingConfiguration = setting.PreserveExistingConfiguration ||
                                            (setting.HasUnreadableConfiguration && plaintextConfiguration == null);
        var protectedConfiguration = preserveExistingConfiguration
            ? null
            : ProtectSettingsJson(plaintextConfiguration);
        var ambientTargetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var targetStoreId = ambientTargetStoreId ?? setting.StoreId;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var existing = await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .FirstOrDefaultAsync(s => s.Id == setting.Id, cancellationToken);

                if (existing != null && existing.StoreId != targetStoreId)
                {
                    var inheritedMethodSettingsJson = existing.MethodSettingsJson;
                    existing = await db.ProviderConfigurations
                        .OfType<PaymentProviderSetting>()
                        .FirstOrDefaultAsync(
                            s => s.StoreId == targetStoreId && s.ProviderKey == setting.ProviderKey,
                            cancellationToken);
                    if (existing == null)
                    {
                        setting.Id = GuidExtensions.NewSequentialGuid;
                        if (string.IsNullOrWhiteSpace(setting.MethodSettingsJson) &&
                            !string.IsNullOrWhiteSpace(inheritedMethodSettingsJson))
                        {
                            setting.MethodSettingsJson = inheritedMethodSettingsJson;
                        }
                    }
                }

                if (existing != null)
                {
                    existing.DisplayName = setting.DisplayName;
                    existing.IsEnabled = setting.IsEnabled;
                    existing.IsTestMode = setting.IsTestMode;
                    existing.IsVaultingEnabled = setting.IsVaultingEnabled;
                    if (!preserveExistingConfiguration)
                    {
                        existing.Configuration = protectedConfiguration;
                    }
                    existing.SortOrder = setting.SortOrder;
                    existing.DateUpdated = DateTime.UtcNow;
                    result.ResultObject = existing;
                }
                else
                {
                    var duplicateAlias = await db.ProviderConfigurations
                        .OfType<PaymentProviderSetting>()
                        .AnyAsync(s => s.StoreId == targetStoreId && s.ProviderKey == setting.ProviderKey, cancellationToken);

                    if (duplicateAlias)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"A configuration for provider '{setting.ProviderAlias}' already exists.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    setting.StoreId = targetStoreId;
                    setting.Configuration = preserveExistingConfiguration
                        ? ProtectSettingsJson(plaintextConfiguration)
                        : protectedConfiguration;
                    setting.DateCreated = DateTime.UtcNow;
                    setting.DateUpdated = DateTime.UtcNow;
                    db.ProviderConfigurations.Add(setting);
                    result.ResultObject = setting;
                }

                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        // Restore unprotected JSON on the detached return value so callers (e.g. controllers) can mask fields
        if (result.ResultObject != null)
        {
            if (preserveExistingConfiguration)
            {
                result.ResultObject.Configuration = TryUnprotectSettingsJson(
                    result.ResultObject.Configuration,
                    result.ResultObject.ProviderAlias,
                    out var resultDecryptionFailed);
                result.ResultObject.HasUnreadableConfiguration = resultDecryptionFailed;
            }
            else
            {
                result.ResultObject.Configuration = plaintextConfiguration;
                result.ResultObject.HasUnreadableConfiguration = false;
            }
        }

        // Refresh cache so provider gets reconfigured
        await RefreshCacheForStoreAsync(targetStoreId, CancellationToken.None);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> DeleteProviderSettingAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var setting = await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .FirstOrDefaultAsync(s => s.Id == id && s.StoreId == targetStoreId, cancellationToken);

                if (setting == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = $"Payment provider setting with ID '{id}' was not found in the active store scope.",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                db.ProviderConfigurations.Remove(setting);
                await db.SaveChangesAsync(cancellationToken);
                result.ResultObject = true;
                return true;
            });
            scope.Complete();
        }

        // Refresh cache
        await RefreshCacheForStoreAsync(targetStoreId, CancellationToken.None);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> SetProviderEnabledAsync(
        Guid settingId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var setting = await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .FirstOrDefaultAsync(s => s.Id == settingId, cancellationToken);

                if (setting == null ||
                    (setting.StoreId.HasValue && setting.StoreId != targetStoreId))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = $"Payment provider setting with ID '{settingId}' was not found.",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                // When toggling an inherited global setting from a secondary store, create/update a store override
                // instead of mutating the global default for all stores.
                if (targetStoreId.HasValue && !setting.StoreId.HasValue)
                {
                    var existingOverride = await db.ProviderConfigurations
                        .OfType<PaymentProviderSetting>()
                        .FirstOrDefaultAsync(
                            s => s.StoreId == targetStoreId && s.ProviderKey == setting.ProviderKey,
                            cancellationToken);

                    if (existingOverride != null)
                    {
                        existingOverride.IsEnabled = enabled;
                        existingOverride.DateUpdated = DateTime.UtcNow;
                    }
                    else
                    {
                        db.ProviderConfigurations.Add(new PaymentProviderSetting
                        {
                            Id = GuidExtensions.NewSequentialGuid,
                            StoreId = targetStoreId,
                            ProviderKey = setting.ProviderKey,
                            DisplayName = setting.DisplayName,
                            IsEnabled = enabled,
                            IsTestMode = setting.IsTestMode,
                            IsVaultingEnabled = setting.IsVaultingEnabled,
                            // Never clone global credentials into a store shadow or override row.
                            Configuration = null,
                            MethodSettingsJson = setting.MethodSettingsJson,
                            SortOrder = setting.SortOrder,
                            DateCreated = DateTime.UtcNow,
                            DateUpdated = DateTime.UtcNow
                        });
                    }
                }
                else
                {
                    setting.IsEnabled = enabled;
                    setting.DateUpdated = DateTime.UtcNow;
                }

                await db.SaveChangesAsync(cancellationToken);
                result.ResultObject = true;

                logger.LogInformation(
                    "Payment provider '{Alias}' has been {Status}.",
                    setting.ProviderAlias,
                    enabled ? "enabled" : "disabled");
                return true;
            });
            scope.Complete();
        }

        // Refresh cache
        await RefreshCacheForStoreAsync(targetStoreId, CancellationToken.None);

        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> UpdateProviderSortOrderAsync(
        IEnumerable<Guid> orderedIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var idList = orderedIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (idList.Count == 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "No provider IDs were provided for reordering.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        try
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var settings = await db.ProviderConfigurations
                        .OfType<PaymentProviderSetting>()
                        .Where(s => idList.Contains(s.Id) && s.StoreId == targetStoreId)
                        .ToListAsync(cancellationToken);

                    if (settings.Count == 0)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = "No matching payment provider settings were found for reordering.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    var settingsById = settings.ToDictionary(s => s.Id);
                    var now = DateTime.UtcNow;

                    for (int i = 0; i < idList.Count; i++)
                    {
                        if (!settingsById.TryGetValue(idList[i], out var setting))
                        {
                            continue;
                        }

                        setting.SortOrder = i;
                        setting.DateUpdated = now;
                    }

                    await db.SaveChangesAsync(cancellationToken);
                    result.ResultObject = true;
                    return true;
                });
                scope.Complete();
            }

            // Refresh cache
            await RefreshCacheAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Failed to reorder payment providers.");
            result.Messages.Add(new ResultMessage
            {
                Message = "Failed to save payment provider order. Please try again.",
                ResultMessageType = ResultMessageType.Error
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while reordering payment providers.");
            result.Messages.Add(new ResultMessage
            {
                Message = "Unexpected error while saving payment provider order.",
                ResultMessageType = ResultMessageType.Error
            });
        }

        return result;
    }

    /// <inheritdoc />
    public void RefreshCache()
    {
        if (IsDisposed)
        {
            return;
        }

        EvictAndRetireSlots(storeId: null);
    }

    /// <inheritdoc />
    public Task RefreshCacheAsync(CancellationToken cancellationToken = default) =>
        RefreshCacheForStoreAsync(storeId: null, cancellationToken);

    private async Task RefreshCacheForStoreAsync(Guid? storeId, CancellationToken cancellationToken)
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            await _cacheLock.WaitAsync(cancellationToken);
        }
        catch (ObjectDisposedException) when (IsDisposed)
        {
            return;
        }

        try
        {
            if (IsDisposed)
            {
                return;
            }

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

    private void RetireSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredPaymentProvider> slot)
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
        if (string.IsNullOrWhiteSpace(settingsJson) || providerSettingsProtector == null)
        {
            return settingsJson;
        }

        return providerSettingsProtector.IsProtected(settingsJson)
            ? settingsJson
            : providerSettingsProtector.Protect(settingsJson);
    }

    internal static string? ValidateTestModeKeyConsistency(
        string providerAlias,
        bool isTestMode,
        string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
        {
            return null;
        }

        var config = new PaymentProviderConfiguration(configurationJson);

        if (string.Equals(providerAlias, Constants.PaymentProviders.Aliases.Stripe, StringComparison.OrdinalIgnoreCase))
        {
            var secretKey = config.GetValue(Constants.PaymentProviders.ConfigKeys.SecretKey)?.Trim();
            var publishableKey = config.GetValue(Constants.PaymentProviders.ConfigKeys.PublishableKey)?.Trim();

            var hasLiveKey =
                (secretKey?.StartsWith("sk_live_", StringComparison.OrdinalIgnoreCase) == true) ||
                (secretKey?.StartsWith("rk_live_", StringComparison.OrdinalIgnoreCase) == true) ||
                (publishableKey?.StartsWith("pk_live_", StringComparison.OrdinalIgnoreCase) == true);
            var hasTestKey =
                (secretKey?.StartsWith("sk_test_", StringComparison.OrdinalIgnoreCase) == true) ||
                (secretKey?.StartsWith("rk_test_", StringComparison.OrdinalIgnoreCase) == true) ||
                (publishableKey?.StartsWith("pk_test_", StringComparison.OrdinalIgnoreCase) == true);

            if (isTestMode && hasLiveKey)
            {
                return "Stripe is set to Test Mode, but a live API key (sk_live_/pk_live_) was provided. Disable Test Mode or use a test key.";
            }

            if (!isTestMode && hasTestKey)
            {
                return "Stripe is set to Live Mode, but a test API key (sk_test_/pk_test_) was provided. Enable Test Mode or use a live key.";
            }
        }
        else if (string.Equals(providerAlias, "mollie", StringComparison.OrdinalIgnoreCase))
        {
            var apiKey = config.GetValue("apiKey")?.Trim();
            if (isTestMode && apiKey?.StartsWith("live_", StringComparison.OrdinalIgnoreCase) == true)
            {
                return "Mollie is set to Test Mode, but a live API key (live_*) was provided. Disable Test Mode or use a test key.";
            }

            if (!isTestMode && apiKey?.StartsWith("test_", StringComparison.OrdinalIgnoreCase) == true)
            {
                return "Mollie is set to Live Mode, but a test API key (test_*) was provided. Enable Test Mode or use a live key.";
            }
        }
        else if (string.Equals(providerAlias, "nets-easy", StringComparison.OrdinalIgnoreCase))
        {
            var secretKey = config.GetValue("secretKey")?.Trim();
            var checkoutKey = config.GetValue("checkoutKey")?.Trim();
            var hasLiveKey =
                secretKey?.StartsWith("live-secret-key-", StringComparison.OrdinalIgnoreCase) == true ||
                checkoutKey?.StartsWith("live-checkout-key-", StringComparison.OrdinalIgnoreCase) == true;
            var hasTestKey =
                secretKey?.StartsWith("test-secret-key-", StringComparison.OrdinalIgnoreCase) == true ||
                checkoutKey?.StartsWith("test-checkout-key-", StringComparison.OrdinalIgnoreCase) == true;

            if (isTestMode && hasLiveKey)
            {
                return "Nets Easy is set to Test Mode, but a live API key (live-*) was provided. Disable Test Mode or use a test key.";
            }

            if (!isTestMode && hasTestKey)
            {
                return "Nets Easy is set to Live Mode, but a test API key (test-*) was provided. Enable Test Mode or use a live key.";
            }
        }
        else if (string.Equals(providerAlias, "revolut", StringComparison.OrdinalIgnoreCase))
        {
            var secretKey = config.GetValue("secretKey")?.Trim();
            var isSandboxKey = secretKey?.StartsWith("sk_sandbox_", StringComparison.OrdinalIgnoreCase) == true;
            var isLiveKey = !isSandboxKey && secretKey?.StartsWith("sk_", StringComparison.OrdinalIgnoreCase) == true;

            if (isTestMode && isLiveKey)
            {
                return "Revolut is set to Test Mode, but a live API key (sk_*) was provided. Disable Test Mode or use a sandbox key (sk_sandbox_*).";
            }

            if (!isTestMode && isSandboxKey)
            {
                return "Revolut is set to Live Mode, but a sandbox API key (sk_sandbox_*) was provided. Enable Test Mode or use a live key.";
            }
        }
        else if (string.Equals(providerAlias, "amazonpay", StringComparison.OrdinalIgnoreCase))
        {
            var publicKeyId = config.GetValue("publicKeyId")?.Trim();
            if (isTestMode && publicKeyId?.StartsWith("LIVE-", StringComparison.OrdinalIgnoreCase) == true)
            {
                return "Amazon Pay is set to Test Mode, but a live Public Key ID (LIVE-*) was provided. Disable Test Mode or use a sandbox key (SANDBOX-*).";
            }

            if (!isTestMode && publicKeyId?.StartsWith("SANDBOX-", StringComparison.OrdinalIgnoreCase) == true)
            {
                return "Amazon Pay is set to Live Mode, but a sandbox Public Key ID (SANDBOX-*) was provided. Enable Test Mode or use a live key (LIVE-*).";
            }
        }
        else if (string.Equals(providerAlias, Constants.PaymentProviders.Aliases.TrueLayer, StringComparison.OrdinalIgnoreCase))
        {
            var clientId = config.GetValue(Constants.PaymentProviders.ConfigKeys.ClientId)?.Trim();
            if (!string.IsNullOrWhiteSpace(clientId))
            {
                var isSandboxClientId = clientId.StartsWith("sandbox-", StringComparison.OrdinalIgnoreCase);
                if (isTestMode && !isSandboxClientId)
                {
                    return "TrueLayer is set to Test Mode, but a live Client ID was provided. Disable Test Mode or use a sandbox Client ID (sandbox-*).";
                }

                if (!isTestMode && isSandboxClientId)
                {
                    return "TrueLayer is set to Live Mode, but a sandbox Client ID (sandbox-*) was provided. Enable Test Mode or use a live Client ID.";
                }
            }
        }

        return null;
    }

    private string? UnprotectSettingsJson(string? settingsJson, string providerAlias)
    {
        if (string.IsNullOrWhiteSpace(settingsJson) || providerSettingsProtector == null)
        {
            return settingsJson;
        }

        if (!providerSettingsProtector.IsProtected(settingsJson))
        {
            return settingsJson;
        }

        try
        {
            return providerSettingsProtector.Unprotect(settingsJson);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to decrypt payment provider settings payload for '{Alias}'.", providerAlias);
            throw;
        }
    }

    private string? TryUnprotectSettingsJson(string? settingsJson, string providerAlias, out bool decryptionFailed)
    {
        decryptionFailed = false;
        try
        {
            return UnprotectSettingsJson(settingsJson, providerAlias);
        }
        catch
        {
            decryptionFailed = true;
            return null;
        }
    }

    // =====================================================
    // Payment Methods
    // =====================================================

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<PaymentMethodDto>> GetEnabledPaymentMethodsAsync(
        CancellationToken cancellationToken = default)
    {
        var enabledProviders = await GetEnabledProvidersAsync(cancellationToken);
        List<PaymentMethodDto> methods = [];

        foreach (var registered in enabledProviders)
        {
            var availableMethods = registered.Provider.GetAvailablePaymentMethods();
            var methodSettings = registered.Setting?.MethodSettings ?? [];

            foreach (var methodDef in availableMethods)
            {
                // Find method setting - if none exists, method is enabled by default
                var methodSetting = methodSettings.FirstOrDefault(ms =>
                    string.Equals(ms.MethodAlias, methodDef.Alias, StringComparison.OrdinalIgnoreCase));

                // Skip disabled methods
                if (methodSetting != null && !methodSetting.IsEnabled)
                {
                    continue;
                }

                // Resolve checkout style - custom style takes precedence over provider default
                var styleSource = methodSetting?.CheckoutStyleOverride ?? methodDef.CheckoutStyle;
                var checkoutStyle = styleSource != null
                    ? new PaymentMethodCheckoutStyleDto
                    {
                        BackgroundColor = styleSource.BackgroundColor,
                        BorderColor = styleSource.BorderColor,
                        TextColor = styleSource.TextColor,
                        SelectedBackgroundColor = styleSource.SelectedBackgroundColor,
                        SelectedBorderColor = styleSource.SelectedBorderColor,
                        SelectedTextColor = styleSource.SelectedTextColor
                    }
                    : null;

                var iconHtml = methodDef.IconHtml
                    ?? ProviderBrandLogoCatalog.GetPaymentMethodIconHtml(
                        methodDef.Alias,
                        registered.Metadata.Alias,
                        methodDef.MethodType);

                methods.Add(new PaymentMethodDto
                {
                    ProviderAlias = registered.Metadata.Alias,
                    MethodAlias = methodDef.Alias,
                    DisplayName = methodSetting?.DisplayNameOverride ?? methodDef.DisplayName,
                    Icon = methodDef.Icon,
                    IconHtml = iconHtml,
                    CheckoutIconHtml = methodDef.CheckoutIconHtml,
                    IconMediaKey = methodSetting?.IconMediaKey,
                    CheckoutStyle = checkoutStyle,
                    Description = methodDef.Description,
                    IntegrationType = methodDef.IntegrationType,
                    RequiresInvoiceBeforeSession = methodDef.RequiresInvoiceBeforeSession,
                    SupportsVaulting = registered.Metadata.SupportsVaultedPayments
                        && registered.Setting?.IsVaultingEnabled == true
                        && (methodDef.IntegrationType == PaymentIntegrationType.HostedFields
                            || methodDef.IntegrationType == PaymentIntegrationType.Widget),
                    SupportsSubscriptions = methodDef.SupportsSubscriptions,
                    IsExpressCheckout = methodDef.IsExpressCheckout,
                    SortOrder = methodSetting?.SortOrder ?? methodDef.DefaultSortOrder,
                    ShowInCheckout = methodSetting?.ShowInCheckout ?? methodDef.ShowInCheckoutByDefault,
                    MethodType = methodDef.MethodType,
                    FeeType = methodSetting?.FeeType ?? PaymentFeeType.None,
                    FeeAmount = methodSetting?.FeeAmount,
                    FeeTaxGroupId = methodSetting?.FeeTaxGroupId,
                    FeeSku = methodSetting?.FeeSku
                });
            }
        }

        return methods
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.DisplayName)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<PaymentMethodDto>> GetExpressCheckoutMethodsAsync(
        CancellationToken cancellationToken = default)
    {
        var allMethods = await GetEnabledPaymentMethodsAsync(cancellationToken);
        var expressMethods = allMethods.Where(m => m.IsExpressCheckout && m.ShowInCheckout).ToList();

        if (expressMethods.Count == 0)
            return [];

        var enabledProviders = await GetEnabledProvidersAsync(cancellationToken);
        return DeduplicateExpressMethodsByMethodType(expressMethods, enabledProviders);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<PaymentMethodDto>> GetCheckoutPaymentMethodsAsync(
        CancellationToken cancellationToken = default)
    {
        var allMethods = await GetEnabledPaymentMethodsAsync(cancellationToken);
        // Filter to methods shown in checkout, excluding express checkout methods
        // (express methods are displayed separately via GetExpressCheckoutMethodsAsync)
        var checkoutMethods = allMethods
            .Where(m => m.ShowInCheckout && !m.IsExpressCheckout)
            .ToList();
        return DeduplicateByMethodType(checkoutMethods);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<PaymentMethodDto>> GetStandardPaymentMethodsAsync(
        CancellationToken cancellationToken = default)
    {
        var allMethods = await GetEnabledPaymentMethodsAsync(cancellationToken);
        var standardMethods = allMethods.Where(m => !m.IsExpressCheckout).ToList();
        return DeduplicateByMethodType(standardMethods);
    }

    /// <inheritdoc />
    public async Task<CheckoutPaymentPreviewDto> GetCheckoutPreviewAsync(
        CancellationToken cancellationToken = default)
    {
        var enabledProviders = await GetEnabledProvidersAsync(cancellationToken);
        List<CheckoutMethodPreviewDto> allMethods = [];

        // Build list of all enabled methods with provider context
        foreach (var registered in enabledProviders)
        {
            var availableMethods = registered.Provider.GetAvailablePaymentMethods();
            var methodSettings = registered.Setting?.MethodSettings ?? [];

            foreach (var methodDef in availableMethods)
            {
                var methodSetting = methodSettings.FirstOrDefault(ms =>
                    string.Equals(ms.MethodAlias, methodDef.Alias, StringComparison.OrdinalIgnoreCase));

                // Skip disabled methods
                if (methodSetting != null && !methodSetting.IsEnabled)
                {
                    continue;
                }

                // Skip methods not shown in checkout
                var showInCheckout = methodSetting?.ShowInCheckout ?? methodDef.ShowInCheckoutByDefault;
                if (!showInCheckout)
                {
                    continue;
                }

                var iconHtml = methodDef.IconHtml
                    ?? ProviderBrandLogoCatalog.GetPaymentMethodIconHtml(
                        methodDef.Alias,
                        registered.Metadata.Alias,
                        methodDef.MethodType);

                allMethods.Add(new CheckoutMethodPreviewDto
                {
                    ProviderAlias = registered.Metadata.Alias,
                    ProviderDisplayName = registered.DisplayName,
                    ProviderSettingId = registered.Setting?.Id ?? Guid.Empty,
                    MethodAlias = methodDef.Alias,
                    DisplayName = methodSetting?.DisplayNameOverride ?? methodDef.DisplayName,
                    Icon = methodDef.Icon,
                    IconHtml = iconHtml,
                    MethodType = methodDef.MethodType,
                    SortOrder = methodSetting?.SortOrder ?? methodDef.DefaultSortOrder,
                    IsActive = true, // Will be updated during deduplication
                    SupportedRegions = methodDef.SupportedRegions?.Select(r => new PaymentMethodRegionDto
                    {
                        Code = r.Code,
                        Name = r.Name
                    }).ToList()
                });
            }
        }

        // Sort by SortOrder then DisplayName
        var sortedMethods = allMethods
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.DisplayName)
            .ToList();

        // Apply deduplication and track winners/losers
        List<CheckoutMethodPreviewDto> expressMethods = [];
        List<CheckoutMethodPreviewDto> standardMethods = [];
        List<CheckoutMethodPreviewDto> redirectMethods = [];
        List<CheckoutMethodPreviewDto> hiddenMethods = [];

        var providerOrder = BuildProviderOrderMap(enabledProviders);
        var expressWinners = new Dictionary<string, CheckoutMethodPreviewDto>(StringComparer.OrdinalIgnoreCase);

        // Track winners per MethodType for standard methods only
        // Redirect methods are NOT deduplicated - they go in their own "Or pay with" section
        var standardWinners = new Dictionary<string, CheckoutMethodPreviewDto>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: categorize express methods in provider sort order -> method sort order -> display name
        // and deduplicate by MethodType so complementary providers (e.g. Stripe Apple/Google Pay/Link + PayPal)
        // can coexist without duplicate wallet buttons.
        List<CheckoutMethodPreviewDto> expressCandidates = [];
        List<CheckoutMethodPreviewDto> nonExpressMethods = [];

        foreach (var method in sortedMethods)
        {
            var provider = enabledProviders.FirstOrDefault(p =>
                string.Equals(p.Metadata.Alias, method.ProviderAlias, StringComparison.OrdinalIgnoreCase));
            var methodDef = provider?.Provider.GetAvailablePaymentMethods()
                .FirstOrDefault(m => string.Equals(m.Alias, method.MethodAlias, StringComparison.OrdinalIgnoreCase));

            var isExpress = methodDef?.IsExpressCheckout ?? false;
            var isRedirect = methodDef?.IntegrationType == PaymentIntegrationType.Redirect;

            if (isExpress)
            {
                expressCandidates.Add(method);
            }
            else if (isRedirect)
            {
                // Redirect methods go to their own section and are NOT deduplicated
                redirectMethods.Add(method);
            }
            else
            {
                nonExpressMethods.Add(method);
            }
        }

        foreach (var method in expressCandidates
                     .OrderBy(m => providerOrder.TryGetValue(m.ProviderAlias, out var rank) ? rank : int.MaxValue)
                     .ThenBy(m => m.SortOrder)
                     .ThenBy(m => m.DisplayName))
        {
            if (string.IsNullOrEmpty(method.MethodType))
            {
                expressMethods.Add(method);
            }
            else if (!expressWinners.TryGetValue(method.MethodType, out var winner))
            {
                expressWinners[method.MethodType] = method;
                expressMethods.Add(method);
            }
            else
            {
                method.IsActive = false;
                method.OutrankedBy = winner.ProviderDisplayName;
                hiddenMethods.Add(method);
            }
        }

        // Pass 2: deduplicate standard (non-express, non-redirect) methods by MethodType
        foreach (var method in nonExpressMethods)
        {
            if (string.IsNullOrEmpty(method.MethodType))
            {
                // Standard methods without a MethodType are not deduplicated
                standardMethods.Add(method);
            }
            else if (!standardWinners.TryGetValue(method.MethodType, out var winner))
            {
                // First one wins (lowest sort order)
                standardWinners[method.MethodType] = method;
                standardMethods.Add(method);
            }
            else
            {
                // This one is outranked
                method.IsActive = false;
                method.OutrankedBy = winner.ProviderDisplayName;
                hiddenMethods.Add(method);
            }
        }

        return new CheckoutPaymentPreviewDto
        {
            ExpressMethods = expressMethods,
            StandardMethods = standardMethods,
            RedirectMethods = redirectMethods,
            HiddenMethods = hiddenMethods
        };
    }

    /// <summary>
    /// Deduplicates payment methods by MethodType.
    /// For form-based methods (HostedFields, DirectForm) with a defined type, only the one with lowest SortOrder is kept.
    /// This prevents duplicate card forms when multiple providers offer the same payment method
    /// (e.g., both Stripe and Braintree offering card payments).
    ///
    /// Redirect methods are NOT deduplicated - they appear individually in the "Or pay with" section,
    /// similar to express checkout methods. This allows multiple redirect options to coexist
    /// (e.g., Stripe Checkout redirect alongside PayPal redirect).
    /// </summary>
    private List<PaymentMethodDto> DeduplicateByMethodType(List<PaymentMethodDto> methods)
    {
        List<PaymentMethodDto> result = [];
        var seenMethodTypes = new Dictionary<string, PaymentMethodDto>();

        foreach (var method in methods.OrderBy(m => m.SortOrder).ThenBy(m => m.DisplayName))
        {
            // Redirect methods are NOT deduplicated - shown individually like express checkout.
            // They appear in the "Or pay with" section, not as radio options competing with form-based methods.
            if (method.IntegrationType == PaymentIntegrationType.Redirect)
            {
                result.Add(method);
                continue;
            }

            // Methods without a MethodType are not deduplicated
            if (string.IsNullOrEmpty(method.MethodType))
            {
                result.Add(method);
                continue;
            }

            // For typed form-based methods, only include the first one (lowest sort order)
            if (!seenMethodTypes.TryGetValue(method.MethodType, out var existingMethod))
            {
                seenMethodTypes[method.MethodType] = method;
                result.Add(method);
            }
            else
            {
                // Log that this method was hidden due to deduplication
                logger.LogDebug(
                    "Payment method '{MethodAlias}' from provider '{ProviderAlias}' hidden - " +
                    "same type ({MethodType}) already provided by '{ExistingProviderAlias}' with lower sort order",
                    method.MethodAlias,
                    method.ProviderAlias,
                    method.MethodType,
                    existingMethod.ProviderAlias);
            }
        }

        return result;
    }

    /// <summary>
    /// Deduplicates express checkout methods by <see cref="PaymentMethodDto.MethodType"/> across enabled providers.
    /// Candidates are evaluated in provider sort order, then method sort order, then display name so complementary
    /// providers (e.g. Stripe Apple Pay/Google Pay/Link + PayPal) appear side-by-side while duplicate wallet types
    /// (e.g. two Apple Pay buttons) are suppressed in favor of the higher-priority provider.
    /// </summary>
    private List<PaymentMethodDto> DeduplicateExpressMethodsByMethodType(
        List<PaymentMethodDto> expressMethods,
        IReadOnlyCollection<RegisteredPaymentProvider> enabledProviders)
    {
        var providerOrder = BuildProviderOrderMap(enabledProviders);
        List<PaymentMethodDto> result = [];
        var seenMethodTypes = new Dictionary<string, PaymentMethodDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var method in expressMethods
                     .OrderBy(m => providerOrder.TryGetValue(m.ProviderAlias, out var rank) ? rank : int.MaxValue)
                     .ThenBy(m => m.SortOrder)
                     .ThenBy(m => m.DisplayName))
        {
            if (string.IsNullOrEmpty(method.MethodType))
            {
                result.Add(method);
                continue;
            }

            if (!seenMethodTypes.TryGetValue(method.MethodType, out var existingMethod))
            {
                seenMethodTypes[method.MethodType] = method;
                result.Add(method);
            }
            else
            {
                logger.LogDebug(
                    "Express payment method '{MethodAlias}' from provider '{ProviderAlias}' hidden - " +
                    "same type ({MethodType}) already provided by '{ExistingProviderAlias}' with higher priority",
                    method.MethodAlias,
                    method.ProviderAlias,
                    method.MethodType,
                    existingMethod.ProviderAlias);
            }
        }

        return result;
    }

    private static Dictionary<string, int> BuildProviderOrderMap(
        IReadOnlyCollection<RegisteredPaymentProvider> enabledProviders)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var provider in enabledProviders)
        {
            map.TryAdd(provider.Metadata.Alias, index++);
        }

        return map;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<PaymentMethodSetting>> GetMethodSettingsAsync(
        Guid providerSettingId,
        CancellationToken cancellationToken = default)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        using var scope = efCoreScopeProvider.CreateScope();
        var settings = await scope.ExecuteWithContextAsync(async db =>
        {
            var providerSetting = await db.ProviderConfigurations
                .OfType<PaymentProviderSetting>()
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == providerSettingId, cancellationToken);

            if (providerSetting == null)
            {
                return [];
            }

            if (providerSetting.StoreId.HasValue &&
                (!targetStoreId.HasValue || providerSetting.StoreId.Value != targetStoreId.Value) &&
                !(storeContext?.IsAllStoresScope ?? false))
            {
                return [];
            }

            return providerSetting.MethodSettings
                .OrderBy(ms => ms.SortOrder)
                .ToList();
        });
        scope.Complete();
        return settings;
    }

    /// <inheritdoc />
    public async Task<CrudResult<PaymentMethodSetting>> SetMethodEnabledAsync(
        Guid providerSettingId,
        string methodAlias,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<PaymentMethodSetting>();

        // Validate provider exists and has this method
        var providerSetting = await GetProviderSettingAsync(providerSettingId, cancellationToken);
        if (providerSetting == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment provider setting with ID '{providerSettingId}' was not found.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var provider = await GetProviderAsync(providerSetting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment provider '{providerSetting.ProviderAlias}' was not found.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var methodDef = provider.Provider.GetAvailablePaymentMethods()
            .FirstOrDefault(m => string.Equals(m.Alias, methodAlias, StringComparison.OrdinalIgnoreCase));

        if (methodDef == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment method '{methodAlias}' is not available for provider '{providerSetting.ProviderAlias}'.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var setting = await ResolveWritableProviderSettingForMethodMutationAsync(
                    db, providerSettingId, targetStoreId, cancellationToken);

                if (setting == null)
                {
                    return false;
                }

                var methodSettings = setting.MethodSettings;
                var existing = methodSettings.FirstOrDefault(ms =>
                    string.Equals(ms.MethodAlias, methodAlias, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.IsEnabled = enabled;
                    existing.DateUpdated = DateTime.UtcNow;
                    result.ResultObject = existing;
                }
                else
                {
                    var newSetting = new PaymentMethodSetting
                    {
                        Id = GuidExtensions.NewSequentialGuid,
                        PaymentProviderSettingId = setting.Id,
                        MethodAlias = methodAlias,
                        IsEnabled = enabled,
                        SortOrder = methodDef.DefaultSortOrder,
                        DateCreated = DateTime.UtcNow,
                        DateUpdated = DateTime.UtcNow
                    };
                    methodSettings.Add(newSetting);
                    result.ResultObject = newSetting;
                }

                setting.SetMethodSettings(methodSettings);
                setting.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        await RefreshCacheAsync(CancellationToken.None);
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<PaymentMethodSetting>> UpdateMethodSettingAsync(
        Guid providerSettingId,
        string methodAlias,
        UpdatePaymentMethodSettingDto request,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<PaymentMethodSetting>();

        // Validate provider exists and has this method
        var providerSetting = await GetProviderSettingAsync(providerSettingId, cancellationToken);
        if (providerSetting == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment provider setting with ID '{providerSettingId}' was not found.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var provider = await GetProviderAsync(providerSetting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment provider '{providerSetting.ProviderAlias}' was not found.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var methodDef = provider.Provider.GetAvailablePaymentMethods()
            .FirstOrDefault(m => string.Equals(m.Alias, methodAlias, StringComparison.OrdinalIgnoreCase));

        if (methodDef == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment method '{methodAlias}' is not available for provider '{providerSetting.ProviderAlias}'.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var setting = await ResolveWritableProviderSettingForMethodMutationAsync(
                    db, providerSettingId, targetStoreId, cancellationToken);

                if (setting == null)
                {
                    return false;
                }

                var methodSettings = setting.MethodSettings;
                var existing = methodSettings.FirstOrDefault(ms =>
                    string.Equals(ms.MethodAlias, methodAlias, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    if (request.IsEnabled.HasValue)
                    {
                        existing.IsEnabled = request.IsEnabled.Value;
                        if (methodDef.IsCheckoutOptIn)
                        {
                            existing.ShowInCheckout = request.IsEnabled.Value;
                        }
                    }

                    if (request.DisplayNameOverride != null)
                    {
                        existing.DisplayNameOverride = string.IsNullOrWhiteSpace(request.DisplayNameOverride)
                            ? null
                            : request.DisplayNameOverride;
                    }

                    if (request.ClearIcon)
                    {
                        existing.IconMediaKey = null;
                    }
                    else if (request.IconMediaKey.HasValue)
                    {
                        existing.IconMediaKey = request.IconMediaKey.Value;
                    }

                    if (request.ClearCheckoutStyle)
                    {
                        existing.CheckoutStyleOverride = null;
                    }
                    else if (request.CheckoutStyleOverride != null)
                    {
                        existing.CheckoutStyleOverride = new PaymentMethodCheckoutStyle
                        {
                            BackgroundColor = request.CheckoutStyleOverride.BackgroundColor,
                            BorderColor = request.CheckoutStyleOverride.BorderColor,
                            TextColor = request.CheckoutStyleOverride.TextColor,
                            SelectedBackgroundColor = request.CheckoutStyleOverride.SelectedBackgroundColor,
                            SelectedBorderColor = request.CheckoutStyleOverride.SelectedBorderColor,
                            SelectedTextColor = request.CheckoutStyleOverride.SelectedTextColor
                        };

                        if (existing.CheckoutStyleOverride.IsEmpty)
                        {
                            existing.CheckoutStyleOverride = null;
                        }
                    }

                    if (request.ClearFee || request.FeeType == PaymentFeeType.None)
                    {
                        existing.FeeType = PaymentFeeType.None;
                        existing.FeeAmount = null;
                        existing.FeeTaxGroupId = null;
                        existing.FeeSku = null;
                    }
                    else if (request.FeeType.HasValue)
                    {
                        existing.FeeType = request.FeeType.Value;
                        existing.FeeAmount = request.FeeAmount.HasValue ? Math.Max(0m, request.FeeAmount.Value) : null;
                        existing.FeeTaxGroupId = request.FeeTaxGroupId;
                        existing.FeeSku = string.IsNullOrWhiteSpace(request.FeeSku) ? null : request.FeeSku.Trim();
                    }

                    existing.DateUpdated = DateTime.UtcNow;
                    result.ResultObject = existing;
                }
                else
                {
                    var effectiveFeeType = request.ClearFee
                        ? PaymentFeeType.None
                        : (request.FeeType ?? PaymentFeeType.None);
                    var newSetting = new PaymentMethodSetting
                    {
                        Id = GuidExtensions.NewSequentialGuid,
                        PaymentProviderSettingId = setting.Id,
                        MethodAlias = methodAlias,
                        IsEnabled = request.IsEnabled ?? true,
                        ShowInCheckout = methodDef.IsCheckoutOptIn ? request.IsEnabled : null,
                        SortOrder = methodDef.DefaultSortOrder,
                        DisplayNameOverride = string.IsNullOrWhiteSpace(request.DisplayNameOverride)
                            ? null
                            : request.DisplayNameOverride,
                        IconMediaKey = request.ClearIcon ? null : request.IconMediaKey,
                        FeeType = effectiveFeeType,
                        FeeAmount = effectiveFeeType == PaymentFeeType.None
                            ? null
                            : (request.FeeAmount.HasValue ? Math.Max(0m, request.FeeAmount.Value) : null),
                        FeeTaxGroupId = effectiveFeeType == PaymentFeeType.None ? null : request.FeeTaxGroupId,
                        FeeSku = effectiveFeeType == PaymentFeeType.None || string.IsNullOrWhiteSpace(request.FeeSku)
                            ? null
                            : request.FeeSku.Trim(),
                        DateCreated = DateTime.UtcNow,
                        DateUpdated = DateTime.UtcNow
                    };

                    if (!request.ClearCheckoutStyle && request.CheckoutStyleOverride != null)
                    {
                        newSetting.CheckoutStyleOverride = new PaymentMethodCheckoutStyle
                        {
                            BackgroundColor = request.CheckoutStyleOverride.BackgroundColor,
                            BorderColor = request.CheckoutStyleOverride.BorderColor,
                            TextColor = request.CheckoutStyleOverride.TextColor,
                            SelectedBackgroundColor = request.CheckoutStyleOverride.SelectedBackgroundColor,
                            SelectedBorderColor = request.CheckoutStyleOverride.SelectedBorderColor,
                            SelectedTextColor = request.CheckoutStyleOverride.SelectedTextColor
                        };

                        if (newSetting.CheckoutStyleOverride.IsEmpty)
                        {
                            newSetting.CheckoutStyleOverride = null;
                        }
                    }

                    methodSettings.Add(newSetting);
                    result.ResultObject = newSetting;
                }

                setting.SetMethodSettings(methodSettings);
                setting.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        await RefreshCacheAsync(CancellationToken.None);
        return result;
    }

    /// <inheritdoc />
    public async Task<CrudResult<bool>> UpdateMethodSortOrderAsync(
        Guid providerSettingId,
        IEnumerable<string> orderedMethodAliases,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        var aliasList = orderedMethodAliases
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => alias.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (aliasList.Count == 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "No payment method aliases were provided for reordering.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var providerSetting = await GetProviderSettingAsync(providerSettingId, cancellationToken);
        if (providerSetting == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment provider setting with ID '{providerSettingId}' was not found.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var provider = await GetProviderAsync(providerSetting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Payment provider '{providerSetting.ProviderAlias}' was not found.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var availableAliases = provider.Provider.GetAvailablePaymentMethods()
            .Select(m => m.Alias)
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        aliasList = aliasList
            .Where(alias => availableAliases.Contains(alias))
            .ToList();

        if (aliasList.Count == 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "No valid payment method aliases were provided for this provider.",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        try
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var trackedSetting = await ResolveWritableProviderSettingForMethodMutationAsync(
                        db, providerSettingId, targetStoreId, cancellationToken);

                    if (trackedSetting == null)
                    {
                        result.Messages.Add(new ResultMessage
                        {
                            Message = $"Payment provider setting with ID '{providerSettingId}' was not found.",
                            ResultMessageType = ResultMessageType.Error
                        });
                        return false;
                    }

                    var methodSettings = trackedSetting.MethodSettings;
                    var now = DateTime.UtcNow;

                    for (int i = 0; i < aliasList.Count; i++)
                    {
                        var alias = aliasList[i];
                        var setting = methodSettings.FirstOrDefault(ms =>
                            string.Equals(ms.MethodAlias, alias, StringComparison.OrdinalIgnoreCase));

                        if (setting == null)
                        {
                            methodSettings.Add(new PaymentMethodSetting
                            {
                                Id = GuidExtensions.NewSequentialGuid,
                                PaymentProviderSettingId = trackedSetting.Id,
                                MethodAlias = alias,
                                IsEnabled = true,
                                SortOrder = i,
                                DateCreated = now,
                                DateUpdated = now
                            });
                        }
                        else
                        {
                            setting.SortOrder = i;
                            setting.DateUpdated = now;
                        }
                    }

                    var nextSortOrder = aliasList.Count;
                    foreach (var setting in methodSettings
                                 .Where(ms => !aliasList.Contains(ms.MethodAlias, StringComparer.OrdinalIgnoreCase))
                                 .OrderBy(ms => ms.SortOrder))
                    {
                        setting.SortOrder = nextSortOrder++;
                        setting.DateUpdated = now;
                    }

                    trackedSetting.SetMethodSettings(methodSettings);
                    trackedSetting.DateUpdated = now;
                    await db.SaveChangesAsync(cancellationToken);
                    result.ResultObject = true;
                    return true;
                });
                scope.Complete();
            }

            await RefreshCacheAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Failed to reorder payment methods for provider setting {ProviderSettingId}.", providerSettingId);
            result.Messages.Add(new ResultMessage
            {
                Message = "Failed to save payment method order. Please try again.",
                ResultMessageType = ResultMessageType.Error
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while reordering payment methods for provider setting {ProviderSettingId}.", providerSettingId);
            result.Messages.Add(new ResultMessage
            {
                Message = "Unexpected error while saving payment method order.",
                ResultMessageType = ResultMessageType.Error
            });
        }

        return result;
    }

    private static async Task<PaymentProviderSetting?> ResolveWritableProviderSettingForMethodMutationAsync(
        MerchelloDbContext db,
        Guid providerSettingId,
        Guid? targetStoreId,
        CancellationToken cancellationToken)
    {
        var setting = await db.ProviderConfigurations
            .OfType<PaymentProviderSetting>()
            .FirstOrDefaultAsync(s => s.Id == providerSettingId, cancellationToken);

        if (setting == null)
        {
            return null;
        }

        // Prevent cross-store mutation of another store's override
        if (setting.StoreId.HasValue && setting.StoreId != targetStoreId)
        {
            return null;
        }

        // When mutating a global row from a secondary store context, clone into a store override row
        // so sibling stores sharing the global configuration are never modified in-place.
        if (targetStoreId.HasValue && !setting.StoreId.HasValue)
        {
            var existingOverride = await db.ProviderConfigurations
                .OfType<PaymentProviderSetting>()
                .FirstOrDefaultAsync(
                    s => s.StoreId == targetStoreId && s.ProviderKey == setting.ProviderKey,
                    cancellationToken);

            if (existingOverride != null)
            {
                return existingOverride;
            }

            var now = DateTime.UtcNow;
            var clonedOverride = new PaymentProviderSetting
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = targetStoreId,
                ProviderKey = setting.ProviderKey,
                DisplayName = setting.DisplayName,
                IsEnabled = setting.IsEnabled,
                IsTestMode = setting.IsTestMode,
                IsVaultingEnabled = setting.IsVaultingEnabled,
                // Never clone global credentials into a store shadow or override row.
                SettingsJson = null,
                MethodSettingsJson = setting.MethodSettingsJson,
                SortOrder = setting.SortOrder,
                CreateDate = now,
                UpdateDate = now
            };
            db.ProviderConfigurations.Add(clonedOverride);
            return clonedOverride;
        }

        return setting;
    }

    /// <inheritdoc />
    public async Task EnsureBuiltInProvidersAsync(CancellationToken cancellationToken = default)
    {
        // Built-in provider aliases that should always exist
        const string manualProviderAlias = Constants.PaymentProviders.Aliases.Manual;
        const string zeroProviderAlias = Constants.PaymentProviders.Aliases.Zero;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                const string giftCardProviderAlias = Constants.PaymentProviders.Aliases.GiftCard;
                var existingKeys = await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .Where(s => s.StoreId == null &&
                                (s.ProviderKey == manualProviderAlias ||
                                 s.ProviderKey == zeroProviderAlias ||
                                 s.ProviderKey == giftCardProviderAlias))
                    .Select(s => s.ProviderKey)
                    .ToListAsync(cancellationToken);

                var addedAny = false;

                if (!existingKeys.Contains(manualProviderAlias, StringComparer.OrdinalIgnoreCase))
                {
                    var manualSetting = new PaymentProviderSetting
                    {
                        Id = GuidExtensions.NewSequentialGuid,
                        ProviderAlias = manualProviderAlias,
                        DisplayName = "Manual Payment",
                        IsEnabled = true,
                        IsTestMode = false,  // Not applicable for manual payments
                        SortOrder = 100,     // Show last
                        DateCreated = DateTime.UtcNow,
                        DateUpdated = DateTime.UtcNow
                    };

                    db.ProviderConfigurations.Add(manualSetting);
                    addedAny = true;

                    logger.LogInformation(
                        "Created built-in payment provider '{ProviderAlias}'.",
                        manualProviderAlias);
                }

                if (!existingKeys.Contains(zeroProviderAlias, StringComparer.OrdinalIgnoreCase))
                {
                    var zeroSetting = new PaymentProviderSetting
                    {
                        Id = GuidExtensions.NewSequentialGuid,
                        ProviderAlias = zeroProviderAlias,
                        DisplayName = "No Payment Required",
                        IsEnabled = true,
                        IsTestMode = false,
                        SortOrder = 200,
                        DateCreated = DateTime.UtcNow,
                        DateUpdated = DateTime.UtcNow
                    };

                    db.ProviderConfigurations.Add(zeroSetting);
                    addedAny = true;

                    logger.LogInformation(
                        "Created built-in payment provider '{ProviderAlias}'.",
                        zeroProviderAlias);
                }

                if (!existingKeys.Contains(giftCardProviderAlias, StringComparer.OrdinalIgnoreCase))
                {
                    var gcSetting = new PaymentProviderSetting
                    {
                        Id = GuidExtensions.NewSequentialGuid,
                        ProviderAlias = giftCardProviderAlias,
                        DisplayName = "Gift Card",
                        IsEnabled = true,
                        IsTestMode = false,
                        SortOrder = 998,
                        DateCreated = DateTime.UtcNow,
                        DateUpdated = DateTime.UtcNow
                    };
                    db.ProviderConfigurations.Add(gcSetting);
                    addedAny = true;

                    logger.LogInformation(
                        "Created built-in payment provider '{ProviderAlias}'.",
                        giftCardProviderAlias);
                }

                if (addedAny)
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                return true;
            });
            scope.Complete();
        }

        // Refresh cache to pick up the new provider
        await RefreshCacheAsync(CancellationToken.None);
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

    private void DisposeSlot(ProviderStoreScopeHelper.CacheSlot<RegisteredPaymentProvider> slot)
    {
        foreach (var registered in slot.Providers)
        {
            if (registered.Provider is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error disposing payment provider {ProviderAlias}", registered.Metadata.Alias);
                }
            }
        }

        try
        {
            slot.ServiceScope.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error disposing payment provider scope");
        }
    }

    /// <summary>
    /// Asynchronously disposes resources used by the manager without blocking a thread-pool thread.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DisposeProviders();

        if (await _cacheLock.WaitAsync(0))
        {
            _cacheLock.Release();
            _cacheLock.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes resources used by the manager.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DisposeProviders();

        if (_cacheLock.Wait(0))
        {
            _cacheLock.Release();
            _cacheLock.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}

