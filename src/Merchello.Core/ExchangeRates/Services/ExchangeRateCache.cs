using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ExchangeRates.Services;

public class ExchangeRateCache(
    ICacheService cache,
    IExchangeRateProviderManager providerManager,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IOptions<MerchelloSettings> merchelloSettings,
    IOptions<ExchangeRateOptions> exchangeRateOptions,
    ILogger<ExchangeRateCache> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null) : IExchangeRateCache
{
    private readonly MerchelloSettings _settings = merchelloSettings.Value;
    private readonly ExchangeRateOptions _options = exchangeRateOptions.Value;

    private async Task<string> GetStoreCurrencyCodeAsync(CancellationToken cancellationToken)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                return runtime.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant();
            }
        }

        return _settings.StoreCurrencyCode.Trim().ToUpperInvariant();
    }

    private static string BuildCacheKey(string storeCurrencyCode) =>
        $"{Constants.CacheKeys.ExchangeRatesPrefix}{storeCurrencyCode.ToUpperInvariant()}";

    public async Task<decimal?> GetRateAsync(
        string fromCurrency,
        string toCurrency,
        CancellationToken cancellationToken = default)
    {
        var quote = await GetRateQuoteAsync(fromCurrency, toCurrency, cancellationToken);
        return quote?.Rate;
    }

    public async Task<ExchangeRateQuote?> GetRateQuoteAsync(
        string fromCurrency,
        string toCurrency,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fromCurrency) || string.IsNullOrWhiteSpace(toCurrency))
        {
            return null;
        }

        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return new ExchangeRateQuote(1m, DateTime.UtcNow, "identity");
        }

        var snapshot = await GetSnapshotAsync(cancellationToken);
        if (snapshot == null)
        {
            return null;
        }

        var rate = CalculateCrossRate(snapshot, fromCurrency, toCurrency);
        if (!rate.HasValue)
        {
            return null;
        }

        return new ExchangeRateQuote(rate.Value, snapshot.TimestampUtc, snapshot.ProviderAlias);
    }

    public async Task<ExchangeRateSnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var storeCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
        var cacheKey = BuildCacheKey(storeCurrency);
        var ttl = TimeSpan.FromMinutes(Math.Max(1, _options.CacheTtlMinutes));
        var snapshot = await cache.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                var fromDb = await TryLoadSnapshotFromDatabaseAsync(ct);
                if (fromDb != null)
                {
                    if (!string.Equals(fromDb.BaseCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
                    {
                        var refreshed = await RefreshAsync(ct);
                        if (refreshed)
                        {
                            var updated = await TryLoadSnapshotFromDatabaseAsync(ct);
                            if (updated != null)
                            {
                                return updated;
                            }
                        }
                    }

                    return fromDb;
                }

                await RefreshAsync(ct);
                return await TryLoadSnapshotFromDatabaseAsync(ct)
                       ?? new ExchangeRateSnapshot(
                           "none",
                           storeCurrency,
                           new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase),
                           DateTime.UtcNow);
            },
            ttl,
            tags: [Constants.CacheTags.ExchangeRates],
            cancellationToken: cancellationToken);

        if (snapshot == null ||
            snapshot.Rates.Count == 0 ||
            string.Equals(snapshot.ProviderAlias, "none", StringComparison.OrdinalIgnoreCase))
        {
            // Do not keep an empty fallback snapshot cached for the full TTL
            await cache.RemoveAsync(cacheKey, cancellationToken);
            return null;
        }

        return NormalizeSnapshot(snapshot);
    }

    public async Task SetSnapshotAsync(ExchangeRateSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeSnapshot(snapshot);
        if (normalized.Rates.Count == 0)
        {
            return;
        }

        await PersistSnapshotToDatabaseAsync(normalized, cancellationToken);
        await InvalidateAsync(cancellationToken);
    }

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var active = await providerManager.GetActiveProviderAsync(cancellationToken);
        if (active == null)
        {
            logger.LogWarning("No active exchange rate provider configured.");
            return false;
        }

        var baseCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
        var result = await active.Provider.GetRatesAsync(baseCurrency, cancellationToken);
        if (!result.Success || result.Rates.Count == 0)
        {
            logger.LogWarning(
                "Failed to refresh exchange rates from {ProviderAlias}: {Error}",
                active.Metadata.Alias,
                result.ErrorMessage ?? "Unknown error");
            return false;
        }

        var snapshot = new ExchangeRateSnapshot(
            active.Metadata.Alias,
            result.BaseCurrency.ToUpperInvariant(),
            result.Rates,
            result.TimestampUtc);

        await SetSnapshotAsync(snapshot, cancellationToken);
        return true;
    }

    public Task InvalidateAsync(CancellationToken cancellationToken = default)
        => cache.RemoveByTagAsync(Constants.CacheTags.ExchangeRates, cancellationToken);

    private static decimal? CalculateCrossRate(ExchangeRateSnapshot snapshot, string fromCurrency, string toCurrency)
    {
        var baseCurrency = snapshot.BaseCurrency;
        var from = fromCurrency.ToUpperInvariant();
        var to = toCurrency.ToUpperInvariant();

        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (string.Equals(from, baseCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return snapshot.Rates.TryGetValue(to, out var direct) && direct > 0m ? direct : null;
        }

        if (string.Equals(to, baseCurrency, StringComparison.OrdinalIgnoreCase))
        {
            if (!snapshot.Rates.TryGetValue(from, out var inverseFrom) || inverseFrom <= 0m)
            {
                return null;
            }

            return 1m / inverseFrom;
        }

        if (!snapshot.Rates.TryGetValue(to, out var baseTo) ||
            !snapshot.Rates.TryGetValue(from, out var baseFrom) ||
            baseTo <= 0m ||
            baseFrom <= 0m)
        {
            return null;
        }

        return baseTo / baseFrom;
    }

    private static ExchangeRateSnapshot NormalizeSnapshot(ExchangeRateSnapshot snapshot)
    {
        var normalizedRates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in snapshot.Rates)
        {
            if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value > 0m)
            {
                normalizedRates[kvp.Key.Trim().ToUpperInvariant()] = kvp.Value;
            }
        }

        return new ExchangeRateSnapshot(
            snapshot.ProviderAlias,
            snapshot.BaseCurrency.ToUpperInvariant(),
            normalizedRates,
            snapshot.TimestampUtc);
    }

    private async Task<ExchangeRateSnapshot?> TryLoadSnapshotFromDatabaseAsync(CancellationToken cancellationToken)
    {
        var cacheKey = Shared.Providers.ProviderStoreScopeHelper.ResolveCacheKey(storeContext);
        using var scope = efCoreScopeProvider.CreateScope();
        var settings = await scope.ExecuteWithContextAsync(async db =>
            await db.ProviderConfigurations
                .OfType<ExchangeRateProviderSetting>()
                .AsNoTracking()
                .Where(s => s.IsEnabled && (s.StoreId == null || (cacheKey != Guid.Empty && s.StoreId == cacheKey)))
                .ToListAsync(cancellationToken));
        scope.Complete();

        var setting = (cacheKey != Guid.Empty ? settings.FirstOrDefault(s => s.StoreId == cacheKey) : null)
            ?? settings.FirstOrDefault(s => !s.StoreId.HasValue);

        if (setting == null || string.IsNullOrWhiteSpace(setting.LastRatesJson))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ExchangeRateSnapshot>(setting.LastRatesJson);
            if (parsed == null || parsed.Rates.Count == 0)
            {
                return null;
            }

            var normalized = NormalizeSnapshot(parsed);
            return normalized.Rates.Count > 0 ? normalized : null;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize exchange rate snapshot from database.");
            return null;
        }
    }

    private async Task PersistSnapshotToDatabaseAsync(ExchangeRateSnapshot snapshot, CancellationToken cancellationToken)
    {
        var normalizedProviderKey = snapshot.ProviderAlias.Trim().ToLowerInvariant();
        var serializedSnapshot = JsonSerializer.Serialize(snapshot);

        var targetStoreId = Shared.Providers.ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);

        async Task PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                var allSettings = await db.ProviderConfigurations
                    .OfType<ExchangeRateProviderSetting>()
                    .Where(s => s.StoreId == targetStoreId || s.StoreId == null)
                    .ToListAsync(cancellationToken);

                var scopedSettings = allSettings.Where(s => s.StoreId == targetStoreId).ToList();
                var targetSetting = scopedSettings.FirstOrDefault(s =>
                        string.Equals(s.ProviderKey, normalizedProviderKey, StringComparison.OrdinalIgnoreCase))
                    ?? scopedSettings.FirstOrDefault(s => s.IsEnabled)
                    ?? allSettings.FirstOrDefault(s =>
                        !s.StoreId.HasValue && string.Equals(s.ProviderKey, normalizedProviderKey, StringComparison.OrdinalIgnoreCase))
                    ?? allSettings.FirstOrDefault(s => !s.StoreId.HasValue && s.IsEnabled);

                if (targetSetting == null)
                {
                    targetSetting = new ExchangeRateProviderSetting
                    {
                        StoreId = targetStoreId,
                        ProviderKey = normalizedProviderKey,
                        IsEnabled = true,
                        CreateDate = DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    };
                    db.ProviderConfigurations.Add(targetSetting);
                }
                else if (!allSettings.Any(s => s.StoreId == targetSetting.StoreId && s.IsEnabled))
                {
                    targetSetting.IsEnabled = true;
                }

                targetSetting.LastRatesJson = serializedSnapshot;
                targetSetting.LastFetchedAt = DateTime.UtcNow;
                targetSetting.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        try
        {
            await PersistAsync();
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Concurrent write detected when persisting exchange rate snapshot for '{ProviderKey}'. Retrying.", normalizedProviderKey);
            await PersistAsync();
        }
    }
}
