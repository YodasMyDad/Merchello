using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Notifications;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.ExchangeRates.Services;

public class ExchangeRateRefreshJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<MerchelloSettings> merchelloSettings,
    IOptions<ExchangeRateOptions> options,
    IRuntimeState runtimeState,
    ILogger<ExchangeRateRefreshJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly MerchelloSettings _settings = merchelloSettings.Value;
    private readonly ExchangeRateOptions _options = options.Value;
    private int _consecutiveFailures;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(ExchangeRateRefreshJob),
                stoppingToken))
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(1, _options.RefreshIntervalMinutes));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (!seedDataInstallationState.IsInstalling &&
                        HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(ExchangeRateRefreshJob)))
                    {
                        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => RefreshOnceAsync(stoppingToken),
                            logger,
                            "exchange rate refresh",
                            stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (IsDatabaseNotReadyException(ex))
                {
                    logger.LogDebug("Database not ready yet, skipping exchange rate refresh cycle.");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Unhandled exception during exchange rate refresh cycle. Job will continue on next tick.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        var fetchedSnapshots = new Dictionary<string, ExchangeRateSnapshot>(StringComparer.OrdinalIgnoreCase);

        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(ExchangeRateRefreshJob),
            async (sp, _, ct) =>
            {
                var providerManager = sp.GetRequiredService<IExchangeRateProviderManager>();
                var exchangeRateCache = sp.GetRequiredService<IExchangeRateCache>();
                var notificationPublisher = sp.GetRequiredService<IMerchelloNotificationPublisher>();

                var active = await providerManager.GetActiveProviderAsync(ct);
                if (active == null)
                {
                    logger.LogWarning("Exchange rate refresh skipped - no active provider configured.");
                    return;
                }

                var storeSettingsService = sp.GetService<IMerchelloStoreSettingsService>();
                var runtimeCurrency = storeSettingsService != null
                    ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.StoreCurrencyCode
                    : null;
                var baseCurrency = (!string.IsNullOrWhiteSpace(runtimeCurrency)
                    ? runtimeCurrency
                    : _settings.StoreCurrencyCode).Trim().ToUpperInvariant();

                // Deduplicate external HTTP fetch for identical (providerConfigId, baseCurrency),
                // while still updating each store's own partitioned cache key.
                var dedupeKey = $"{active.Setting?.Id ?? Guid.Empty:N}:{baseCurrency}";
                if (fetchedSnapshots.TryGetValue(dedupeKey, out var cachedSnapshot))
                {
                    await exchangeRateCache.SetSnapshotAsync(cachedSnapshot, ct);
                    return;
                }

                var snapshot = await RefreshStoreRatesAsync(active, baseCurrency, exchangeRateCache, notificationPublisher, ct);
                if (snapshot != null)
                {
                    fetchedSnapshots[dedupeKey] = snapshot;
                }
            },
            cancellationToken);
    }

    private async Task<ExchangeRateSnapshot?> RefreshStoreRatesAsync(
        RegisteredExchangeRateProvider active,
        string baseCurrency,
        IExchangeRateCache exchangeRateCache,
        IMerchelloNotificationPublisher notificationPublisher,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await active.Provider.GetRatesAsync(baseCurrency, cancellationToken);
            if (!result.Success || result.Rates.Count == 0)
            {
                _consecutiveFailures++;
                await PublishNotificationSafelyAsync(
                    notificationPublisher,
                    new ExchangeRateFetchFailedNotification(
                        active.Metadata.Alias,
                        baseCurrency,
                        result.ErrorMessage,
                        _consecutiveFailures),
                    cancellationToken);

                logger.LogWarning(
                    "Exchange rate refresh failed ({Failures} consecutive) for {ProviderAlias}: {Error}",
                    _consecutiveFailures,
                    active.Metadata.Alias,
                    result.ErrorMessage ?? "Unknown error");
                return null;
            }

            _consecutiveFailures = 0;

            var snapshot = new ExchangeRateSnapshot(
                active.Metadata.Alias,
                result.BaseCurrency.ToUpperInvariant(),
                result.Rates,
                result.TimestampUtc);

            await exchangeRateCache.SetSnapshotAsync(snapshot, cancellationToken);

            await PublishNotificationSafelyAsync(
                notificationPublisher,
                new ExchangeRatesRefreshedNotification(
                    active.Metadata.Alias,
                    result.BaseCurrency.ToUpperInvariant(),
                    result.TimestampUtc,
                    result.Rates.Count),
                cancellationToken);

            logger.LogInformation(
                "Exchange rates refreshed from {ProviderAlias} ({RateCount} rates, base {BaseCurrency})",
                active.Metadata.Alias,
                result.Rates.Count,
                result.BaseCurrency);

            return snapshot;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during shutdown.
            return null;
        }
        catch (Exception ex) when (HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            _consecutiveFailures++;
            await PublishNotificationSafelyAsync(
                notificationPublisher,
                new ExchangeRateFetchFailedNotification(
                    active.Metadata.Alias,
                    baseCurrency,
                    ex.Message,
                    _consecutiveFailures),
                cancellationToken);
            logger.LogWarning(ex, "Exchange rate refresh error for {ProviderAlias}", active.Metadata.Alias);
            return null;
        }
    }

    private async Task PublishNotificationSafelyAsync<TNotification>(
        IMerchelloNotificationPublisher notificationPublisher,
        TNotification notification,
        CancellationToken cancellationToken)
        where TNotification : Umbraco.Cms.Core.Notifications.INotification
    {
        try
        {
            await notificationPublisher.PublishAsync(notification, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish {NotificationType} from exchange rate refresh job.", typeof(TNotification).Name);
        }
    }
}
