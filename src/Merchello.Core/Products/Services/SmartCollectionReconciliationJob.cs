using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Cluster-safe periodic reconciliation job for automated (Smart) product collections.
/// Ensures time-sensitive rules (e.g., rolling <c>DateCreated</c> windows) and any out-of-band
/// catalog or inventory changes stay synchronized in <c>merchelloProductRootCollections</c>.
/// </summary>
public class SmartCollectionReconciliationJob(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ISeedDataInstallationState seedDataInstallationState,
    ILogger<SmartCollectionReconciliationJob> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(15);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(SmartCollectionReconciliationJob),
                stoppingToken))
        {
            return;
        }

        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(SmartCollectionReconciliationJob)))
                {
                    await RunReconciliationPassAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug(ex, "Database not ready yet, skipping smart collection reconciliation check.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error while running SmartCollectionReconciliationJob.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Executes one full automated collection reconciliation pass. Exposed for deterministic testing.
    /// </summary>
    public async Task<int> RunReconciliationPassAsync(CancellationToken ct = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var smartCollectionService = scope.ServiceProvider.GetRequiredService<ISmartCollectionService>();

        var changes = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
            () => smartCollectionService.ReconcileAllAutomatedCollectionsAsync(ct),
            logger,
            "smart collection reconciliation",
            ct);

        if (changes > 0)
        {
            logger.LogInformation(
                "SmartCollectionReconciliationJob synchronized {Changes} automated collection membership change(s).",
                changes);
        }

        return changes;
    }

    internal static bool IsDatabaseNotReadyException(Exception ex)
    {
        var msg = ex.ToString();
        return msg.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase);
    }
}
