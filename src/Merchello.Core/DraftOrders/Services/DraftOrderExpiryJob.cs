using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// Periodically marks expired draft-order payment links and releases expired timed inventory holds.
/// </summary>
public class DraftOrderExpiryJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IRuntimeState runtimeState,
    ILogger<DraftOrderExpiryJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollingInterval = TimeSpan.FromMinutes(15);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState, serverRoleAccessor, logger, nameof(DraftOrderExpiryJob), stoppingToken))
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

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (seedDataInstallationState.IsInstalling)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(DraftOrderExpiryJob)))
                {
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => RunCycleAsync(stoppingToken),
                        logger,
                        "DraftOrderExpiryJob cycle",
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug(ex, "DraftOrderExpiryJob skipped cycle because database tables are not ready yet.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error during DraftOrderExpiryJob cycle.");
            }

            try
            {
                await Task.Delay(PollingInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(DraftOrderExpiryJob),
            async (sp, _, token) =>
            {
                var draftOrderService = sp.GetRequiredService<IDraftOrderService>();
                var expiredCount = await draftOrderService.ProcessExpirationsAsync(token);
                if (expiredCount > 0)
                {
                    logger.LogInformation("DraftOrderExpiryJob expired {Count} draft order(s).", expiredCount);
                }
            },
            ct);
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        var msg = $"{ex.Message} {ex.InnerException?.Message}";
        return msg.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase);
    }
}
