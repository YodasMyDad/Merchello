using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.Mcp.Services;

public class McpMaintenanceJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IRuntimeState runtimeState,
    ILogger<McpMaintenanceJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(2);
    private readonly TimeSpan _interval = TimeSpan.FromHours(1);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(McpMaintenanceJob),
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
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(McpMaintenanceJob)))
                {
                    await RunCycleAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsMissingTableError(ex))
            {
                logger.LogDebug(ex, "MCP tables not yet migrated; skipping McpMaintenanceJob cycle.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in McpMaintenanceJob.");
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

    internal async Task RunCycleAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var maintenanceService = scope.ServiceProvider.GetRequiredService<IMcpMaintenanceService>();
        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
            () => maintenanceService.RunCleanupAsync(stoppingToken),
            logger,
            "MCP maintenance cleanup cycle",
            stoppingToken);

        // Asked in every cycle: during a rolling upgrade a server of the earlier version still writes hashes without a key
        var replaced = 1;
        while (replaced > 0)
        {
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                async () => replaced = await maintenanceService.ReplaceUnkeyedIpHashesAsync(stoppingToken),
                logger,
                "MCP IP address hash upgrade",
                stoppingToken);
        }
    }

    private static bool IsMissingTableError(Exception ex)
    {
        var current = ex;
        while (current != null)
        {
            if (current.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }
}
