using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.DataSync.Services;

public class DataSyncWorkerJob(
    IServiceScopeFactory serviceScopeFactory,
    IDataSyncQueueSignal queueSignal,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<DataSyncSettings> settings,
    IRuntimeState runtimeState,
    ILogger<DataSyncWorkerJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly DataSyncSettings _settings = settings.Value;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(DataSyncWorkerJob),
                stoppingToken))
        {
            return;
        }

        // Wait briefly past startup migrations unless a user explicitly enqueues a run
        var startupDelay = TimeSpan.FromSeconds(15);
        try
        {
            await queueSignal.WaitAsync(startupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Recover any runs interrupted by a prior crash/restart
        try
        {
            if (!seedDataInstallationState.IsInstalling &&
                HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(DataSyncWorkerJob)))
            {
                using var scope = serviceScopeFactory.CreateScope();
                var dataSyncService = scope.ServiceProvider.GetRequiredService<IDataSyncService>();
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => dataSyncService.RecoverStaleRunsAsync(recoverAllRunning: true, stoppingToken),
                    logger,
                    "data sync stale-run startup recovery",
                    stoppingToken);
            }
        }
        catch (Exception ex) when (IsDatabaseNotReady(ex))
        {
            logger.LogDebug("Database not ready yet, skipping data sync startup recovery.");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error recovering stale DataSync runs on startup.");
        }

        var pollInterval = TimeSpan.FromSeconds(Math.Max(2, _settings.WorkerIntervalSeconds));
        logger.LogInformation("DataSyncWorkerJob started (channel-signaled, fallback poll {Interval}s).", pollInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(DataSyncWorkerJob)))
                {
                    using var scope = serviceScopeFactory.CreateScope();
                    var dataSyncService = scope.ServiceProvider.GetRequiredService<IDataSyncService>();
                    var processed = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => dataSyncService.TryProcessNextQueuedRunAsync(stoppingToken),
                        logger,
                        "data sync worker cycle",
                        stoppingToken);

                    if (processed)
                    {
                        continue;
                    }
                }
            }
            catch (Exception ex) when (IsDatabaseNotReady(ex))
            {
                logger.LogDebug("Database not ready yet, skipping data sync worker cycle.");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in DataSyncWorkerJob loop.");
            }

            try
            {
                await queueSignal.WaitAsync(pollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static bool IsDatabaseNotReady(Exception ex) =>
        ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
        ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
        ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
}
