using System.Text.Json;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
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

    private static readonly string ExchangeRatesDomainSegment =
        Constants.CacheKeys.ExchangeRatesPrefix.StartsWith("merchello:", StringComparison.OrdinalIgnoreCase)
            ? Constants.CacheKeys.ExchangeRatesPrefix["merchello:".Length..].TrimEnd(':')
            : "exchange-rates";

    private string BuildCacheKey(string storeCurrencyCode)
    {
        var storeKey = Shared.Providers.ProviderStoreScopeHelper.ResolveCacheKey(storeContext);
        var normalizedCurrency = storeCurrencyCode.ToUpperInvariant();
        return storeKey == Guid.Empty
            ? $"{Constants.CacheKeys.ExchangeRatesPrefix}{normalizedCurrency}"
            : StoreCacheKeyHelper.BuildKey(storeKey, ExchangeRatesDomainSegment, normalizedCurrency);
    }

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
        var maxSnapshotAgeMinutes = Math.Max(1, Math.Max(_options.RefreshIntervalMinutes, _options.CacheTtlMinutes));
        var maxSnapshotAge = TimeSpan.FromMinutes(maxSnapshotAgeMinutes);
        var usedStaleFallback = false;

        var snapshot = await cache.GetOrCreateAsync(
            cacheKey,
            async ct =>
            {
                var fromDb = await TryLoadSnapshotFromDatabaseAsync(storeCurrency, ct);
                if (fromDb != null)
                {
                    var baseMismatch = !string.Equals(fromDb.Value.Snapshot.BaseCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase);
                    var isStale = !fromDb.Value.LastFetchedAtUtc.HasValue ||
                                  (DateTime.UtcNow - fromDb.Value.LastFetchedAtUtc.Value) > maxSnapshotAge;

                    if (baseMismatch || isStale)
                    {
                        var refreshed = await RefreshAsync(ct);
                        if (refreshed)
                        {
                            var updated = await TryLoadSnapshotFromDatabaseAsync(storeCurrency, ct);
                            if (updated != null)
                            {
                                return updated.Value.Snapshot;
                            }
                        }

                        if (isStale)
                        {
                            usedStaleFallback = true;
                            logger.LogWarning(
                                "Exchange rate snapshot for {StoreCurrency} is stale (LastFetchedAt={LastFetchedAt:O}, MaxAgeMinutes={MaxAgeMinutes}); provider refresh failed, falling back to stale rates temporarily.",
                                storeCurrency,
                                fromDb.Value.LastFetchedAtUtc,
                                maxSnapshotAgeMinutes);
                        }
                    }

                    return fromDb.Value.Snapshot;
                }

                await RefreshAsync(ct);
                var loaded = await TryLoadSnapshotFromDatabaseAsync(storeCurrency, ct);
                return loaded?.Snapshot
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

        if (usedStaleFallback)
        {
            // Short-cache stale fallback (max 5 minutes) so recovery is prompt once upstream is reachable again.
            var fallbackTtl = TimeSpan.FromMinutes(Math.Min(Math.Max(1, _options.CacheTtlMinutes), 5));
            if (fallbackTtl < ttl)
            {
                await cache.RemoveAsync(cacheKey, cancellationToken);
                await cache.GetOrCreateAsync(
                    cacheKey,
                    _ => Task.FromResult(snapshot),
                    fallbackTtl,
                    tags: [Constants.CacheTags.ExchangeRates],
                    cancellationToken: cancellationToken);
            }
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
        // Only evict the affected store + base-currency cache key so multi-currency stores do not
        // repeatedly evict each other's cached exchange-rate snapshots.
        await cache.RemoveAsync(BuildCacheKey(normalized.BaseCurrency), cancellationToken);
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

        return snapshot with
        {
            BaseCurrency = snapshot.BaseCurrency.ToUpperInvariant(),
            Rates = normalizedRates
        };
    }

    private sealed class MultiCurrencySnapshotEnvelope
    {
        public Dictionary<string, ExchangeRateSnapshot> SnapshotsByBaseCurrency { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// When the rates of each base currency were fetched. Not the same as the snapshot's own timestamp, which is the
        /// provider's: the European Central Bank, for example, gives the rates of Friday until Monday afternoon.
        /// </summary>
        public Dictionary<string, DateTime> FetchedAtUtcByBaseCurrency { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads the stored snapshots by base currency. The fetch time is null when it is unknown: earlier versions kept one
    /// time for all base currencies together, and that says nothing about each of them.
    /// </summary>
    private Dictionary<string, (ExchangeRateSnapshot Snapshot, DateTime? FetchedAtUtc)> ParseSnapshotsMap(
        string? json,
        DateTime? lastFetchedAtUtc)
    {
        var map = new Dictionary<string, (ExchangeRateSnapshot Snapshot, DateTime? FetchedAtUtc)>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return map;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(nameof(MultiCurrencySnapshotEnvelope.SnapshotsByBaseCurrency), out _))
            {
                var envelope = JsonSerializer.Deserialize<MultiCurrencySnapshotEnvelope>(json);
                if (envelope?.SnapshotsByBaseCurrency != null)
                {
                    foreach (var kvp in envelope.SnapshotsByBaseCurrency)
                    {
                        if (kvp.Value != null && kvp.Value.Rates.Count > 0)
                        {
                            var normalized = NormalizeSnapshot(kvp.Value);
                            if (normalized.Rates.Count > 0)
                            {
                                map[normalized.BaseCurrency] = (
                                    normalized,
                                    envelope.FetchedAtUtcByBaseCurrency?.TryGetValue(kvp.Key, out var fetchedAtUtc) == true
                                        ? fetchedAtUtc
                                        : null);
                            }
                        }
                    }
                }

                return map;
            }

            var legacy = JsonSerializer.Deserialize<ExchangeRateSnapshot>(json);
            if (legacy != null && legacy.Rates.Count > 0)
            {
                var normalized = NormalizeSnapshot(legacy);
                if (normalized.Rates.Count > 0)
                {
                    map[normalized.BaseCurrency] = (normalized, lastFetchedAtUtc);
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize exchange rate snapshot from database.");
        }

        return map;
    }

    private async Task<(ExchangeRateSnapshot Snapshot, DateTime? LastFetchedAtUtc)?> TryLoadSnapshotFromDatabaseAsync(
        string? preferredBaseCurrency,
        CancellationToken cancellationToken)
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

        var map = ParseSnapshotsMap(setting.LastRatesJson, setting.LastFetchedAt);
        if (map.Count == 0)
        {
            return null;
        }

        var loaded = !string.IsNullOrWhiteSpace(preferredBaseCurrency) &&
                     map.TryGetValue(preferredBaseCurrency.Trim().ToUpperInvariant(), out var exact)
            ? exact
            : map.Values.OrderByDescending(s => s.Snapshot.TimestampUtc).First();

        return (loaded.Snapshot with { FetchedAtUtc = loaded.FetchedAtUtc }, loaded.FetchedAtUtc);
    }

    private async Task PersistSnapshotToDatabaseAsync(ExchangeRateSnapshot snapshot, CancellationToken cancellationToken)
    {
        var normalizedProviderKey = snapshot.ProviderAlias.Trim().ToLowerInvariant();
        var targetStoreId = Shared.Providers.ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);

        async Task PersistAsync()
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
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

                // Merge by base currency so stores sharing a global exchange-rate provider with different
                // store currencies (e.g. USD + EUR) do not overwrite each other's snapshot.
                var fetchedAtUtc = DateTime.UtcNow;
                var existingMap = ParseSnapshotsMap(targetSetting.LastRatesJson, targetSetting.LastFetchedAt);
                var fetchedSnapshot = snapshot with { FetchedAtUtc = fetchedAtUtc };
                existingMap[snapshot.BaseCurrency] = (fetchedSnapshot, fetchedAtUtc);

                var serialized = existingMap.Count == 1
                    ? JsonSerializer.Serialize(fetchedSnapshot)
                    : JsonSerializer.Serialize(new MultiCurrencySnapshotEnvelope
                    {
                        SnapshotsByBaseCurrency = existingMap.ToDictionary(x => x.Key, x => x.Value.Snapshot),
                        FetchedAtUtcByBaseCurrency = existingMap
                            .Where(x => x.Value.FetchedAtUtc.HasValue)
                            .ToDictionary(x => x.Key, x => x.Value.FetchedAtUtc!.Value)
                    });

                targetSetting.LastRatesJson = serialized;
                targetSetting.LastFetchedAt = fetchedAtUtc;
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
