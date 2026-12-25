using Merchello.Core.Data;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.DataSync.Services;

public class DataSyncCleanupJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IRuntimeState runtimeState,
    ILogger<DataSyncCleanupJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _interval = TimeSpan.FromHours(6);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        // Every server, not only the scheduling one: each can have its own disk with customers' files on it.
        if (!await HostedServiceRuntimeGate.WaitForRunLevelAsync(
                runtimeState,
                logger,
                nameof(DataSyncCleanupJob),
                stoppingToken))
        {
            return;
        }

        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(_interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(DataSyncCleanupJob)))
                {
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        async () =>
                        {
                            using var scope = serviceScopeFactory.CreateScope();
                            var dataSyncService = scope.ServiceProvider.GetRequiredService<IDataSyncService>();
                            await dataSyncService.CleanupExpiredAsync(stoppingToken);
                        },
                        logger,
                        "data sync cleanup cycle",
                        stoppingToken);
                }

                if (!seedDataInstallationState.IsInstalling)
                {
                    using var scope = serviceScopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IDataSyncService>().DeleteUnusedLocalFilesAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (DatabaseCancellation.IsCausedBy(ex, stoppingToken))
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug("Database not ready yet, skipping DataSyncCleanupJob cycle.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in DataSyncCleanupJob.");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }
}
