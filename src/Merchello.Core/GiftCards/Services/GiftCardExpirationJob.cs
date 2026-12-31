using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Background job that expires overdue gift cards and triggers pre-expiry warning notifications.
/// Guarded by HostedServiceRuntimeGate, IServerRoleAccessor, and ISeedDataInstallationState.
/// </summary>
public class GiftCardExpirationJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IRuntimeState runtimeState,
    ILogger<GiftCardExpirationJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollingInterval = TimeSpan.FromHours(1);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState, serverRoleAccessor, logger, nameof(GiftCardExpirationJob), stoppingToken))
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

                if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(GiftCardExpirationJob)))
                {
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => RunCycleAsync(stoppingToken),
                        logger,
                        "GiftCardExpirationJob cycle",
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug(ex, "GiftCardExpirationJob skipped cycle because database tables are not ready yet.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error during GiftCardExpirationJob cycle.");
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
        await MultiStoreBackgroundJobHelper.ForEachStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(GiftCardExpirationJob),
            async (sp, store, token) =>
            {
                var giftCardService = sp.GetRequiredService<IGiftCardService>();
                // Nobody can spend a card in an archived store, so it sends no reminder to do so.
                var expiredCount = store is { IsActive: false }
                    ? 0
                    : await giftCardService.ProcessExpirationsAsync(expiringWarningDays: 7, token);
                if (expiredCount > 0)
                {
                    logger.LogInformation("GiftCardExpirationJob expired {Count} gift card(s).", expiredCount);
                }

                var recoveredCount = await giftCardService.RecoverLostReversalsAsync(token);
                if (recoveredCount > 0)
                {
                    logger.LogWarning(
                        "GiftCardExpirationJob put back {Count} gift card redemption(s) that did not become a payment.",
                        recoveredCount);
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
