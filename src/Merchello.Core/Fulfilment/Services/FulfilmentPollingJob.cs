using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Background service that polls fulfilment providers for order status updates.
/// Runs periodically to check for status changes on orders submitted to 3PLs.
/// Only polls providers that support polling and have orders in relevant statuses.
/// </summary>
public class FulfilmentPollingJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<FulfilmentSettings> settings,
    IRuntimeState runtimeState,
    ILogger<FulfilmentPollingJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly FulfilmentSettings _settings = settings.Value;
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(3);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(FulfilmentPollingJob),
                stoppingToken))
        {
            return;
        }

        var pollingIntervalMinutes = Math.Max(1, _settings.PollingIntervalMinutes);

        logger.LogInformation("FulfilmentPollingJob started with {Interval} minute polling interval",
            pollingIntervalMinutes);

        // Wait for migrations to complete before first check
        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var pollingInterval = TimeSpan.FromMinutes(pollingIntervalMinutes);
        using var timer = new PeriodicTimer(pollingInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(FulfilmentPollingJob)))
                {
                    await PollAllProvidersAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                // Database not ready yet (migrations still running), silently skip this cycle
                logger.LogDebug("Database not ready yet, skipping fulfilment polling");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during fulfilment status polling");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Expected when stoppingToken is cancelled
                break;
            }
        }

        logger.LogInformation("FulfilmentPollingJob stopped");
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        // Check if this is a "table doesn't exist" error (migrations not yet complete)
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task PollAllProvidersAsync(CancellationToken stoppingToken)
    {
        var polledStoreConfigs = new HashSet<(Guid StoreId, Guid ConfigId)>();

        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(FulfilmentPollingJob),
            async (sp, store, ct) =>
            {
                var providerManager = sp.GetRequiredService<IFulfilmentProviderManager>();
                var fulfilmentService = sp.GetRequiredService<IFulfilmentService>();

                var providers = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => providerManager.GetEnabledProvidersAsync(ct),
                    logger,
                    "load enabled fulfilment providers for polling",
                    ct);
                var pollingProviders = providers
                    .Where(p => p.Metadata.SupportsPolling && p.Configuration != null)
                    .ToList();

                var storeId = store?.Id ?? Guid.Empty;
                foreach (var registeredProvider in pollingProviders)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    if (!polledStoreConfigs.Add((storeId, registeredProvider.Configuration!.Id)))
                    {
                        continue;
                    }

                    try
                    {
                        await PollProviderAsync(registeredProvider, fulfilmentService, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error polling provider {ProviderKey}", registeredProvider.Metadata.Key);
                    }
                }
            },
            stoppingToken);
    }

    private async Task PollProviderAsync(
        RegisteredFulfilmentProvider registeredProvider,
        IFulfilmentService fulfilmentService,
        CancellationToken stoppingToken)
    {
        var providerKey = registeredProvider.Metadata.Key;
        var configId = registeredProvider.Configuration!.Id;

        // Get orders that need polling for this provider
        var orders = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
            () => fulfilmentService.GetOrdersForPollingAsync(configId, stoppingToken),
            logger,
            $"load orders for polling provider {providerKey}",
            stoppingToken);

        if (orders.Count == 0)
        {
            logger.LogDebug("No orders to poll for provider {ProviderKey}", providerKey);
            return;
        }

        // Extract provider references
        var providerReferences = orders
            .Where(o => !string.IsNullOrEmpty(o.FulfilmentProviderReference))
            .Select(o => o.FulfilmentProviderReference!)
            .Distinct()
            .ToList();

        if (providerReferences.Count == 0)
        {
            return;
        }

        logger.LogDebug("Polling {Count} orders from provider {ProviderKey}", providerReferences.Count, providerKey);

        // Poll the provider (outside any SQLite lock retry loop so external API calls are not duplicated)
        var statusUpdates = await registeredProvider.Provider.PollOrderStatusAsync(providerReferences, stoppingToken);

        if (statusUpdates.Count == 0)
        {
            logger.LogDebug("No status updates from provider {ProviderKey}", providerKey);
            return;
        }

        logger.LogInformation("Received {Count} status updates from provider {ProviderKey}",
            statusUpdates.Count, providerKey);

        // Process each status update with per-update SQLite lock retry
        var polledConfigId = registeredProvider.Configuration?.Id;
        foreach (var rawUpdate in statusUpdates)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            var update = rawUpdate with
            {
                ProviderConfigurationId = polledConfigId,
                ProviderKey = providerKey
            };

            try
            {
                var result = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => fulfilmentService.ProcessStatusUpdateAsync(update, stoppingToken),
                    logger,
                    $"process fulfilment status update {update.ProviderReference}",
                    stoppingToken);

                if (result.Success)
                {
                    logger.LogDebug("Processed status update for order reference {Reference}: {Status}",
                        update.ProviderReference, update.MappedStatus);
                }
                else
                {
                    logger.LogWarning("Failed to process status update for reference {Reference}: {Errors}",
                        update.ProviderReference, string.Join(", ", result.Messages.Select(m => m.Message)));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Exception processing status update for reference {Reference}",
                    update.ProviderReference);
            }
        }
    }
}
