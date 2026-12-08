using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Background job that periodically purges expired anonymous baskets from <c>merchelloBaskets</c>.
/// Runs only on scheduling Umbraco nodes (<see cref="ServerRole.Single"/> or <see cref="ServerRole.SchedulingPublisher"/>).
/// </summary>
public class BasketCleanupJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<CheckoutSettings> options,
    IRuntimeState runtimeState,
    ILogger<BasketCleanupJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly CheckoutSettings _settings = options.Value;
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(10);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(BasketCleanupJob),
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

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (seedDataInstallationState.IsInstalling)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                var interval = TimeSpan.FromHours(Math.Max(1, _settings.BasketCleanupIntervalHours));

                if (_settings.AnonymousBasketRetentionDays > 0 &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(BasketCleanupJob)))
                {
                    var maxAge = TimeSpan.FromDays(_settings.AnonymousBasketRetentionDays);
                    try
                    {
                        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => RunCleanupCycleAsync(maxAge, stoppingToken),
                            logger,
                            "anonymous basket cleanup cycle",
                            stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (IsDatabaseNotReadyException(ex))
                    {
                        logger.LogDebug("Database not ready yet, skipping anonymous basket cleanup cycle.");
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error in anonymous basket cleanup cycle.");
                    }
                }

                await Task.Delay(interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Anonymous basket cleanup job stopped.");
        }
    }

    private async Task RunCleanupCycleAsync(TimeSpan maxAge, CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var cleanupService = scope.ServiceProvider.GetRequiredService<IBasketCleanupService>();
        await cleanupService.CleanupExpiredAnonymousBasketsAsync(maxAge, ct);
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }
}
