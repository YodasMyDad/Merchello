using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.BackInStock.Services;

/// <summary>
/// Cluster-safe batched background job that dispatches Back-in-Stock Waitlist emails
/// whenever tracked product stock (including exploded bundle components) transitions from &lt;= 0 to &gt; 0.
/// Reacts promptly to <see cref="IBackInStockNotificationTrigger"/> signals (debounced) with a 2-minute safety poll.
/// </summary>
public class BackInStockNotificationJob(
    IServiceScopeFactory serviceScopeFactory,
    IBackInStockNotificationTrigger trigger,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ISeedDataInstallationState seedDataInstallationState,
    ILogger<BackInStockNotificationJob> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FallbackPollInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(5);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(BackInStockNotificationJob),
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

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(BackInStockNotificationJob)))
                {
                    await ProcessAllStoresAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug(ex, "Database not ready yet, skipping Back-in-Stock waitlist processing.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error while running BackInStockNotificationJob.");
            }

            try
            {
                var wasSignaled = await trigger.WaitForSignalAsync(FallbackPollInterval, stoppingToken);
                if (wasSignaled && !stoppingToken.IsCancellationRequested)
                {
                    // Short debounce so bursts of stock adjustments batch cleanly
                    await Task.Delay(DebounceDelay, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Executes one full multi-store pass. Exposed for deterministic integration tests.
    /// </summary>
    public async Task<int> ProcessAllStoresAsync(CancellationToken ct = default)
    {
        var totalNotified = 0;
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(BackInStockNotificationJob),
            async (scopedProvider, _, token) =>
            {
                var service = scopedProvider.GetRequiredService<IBackInStockService>();
                var count = await service.ProcessRestockNotificationsAsync(token);
                Interlocked.Add(ref totalNotified, count);
            },
            ct);

        return totalNotified;
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        var msg = ex.ToString();
        return msg.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase);
    }
}
