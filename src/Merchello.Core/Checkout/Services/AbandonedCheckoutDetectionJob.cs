using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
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
/// Background job that handles abandoned checkout detection and recovery email scheduling.
/// Responsibilities:
/// 1. Detect abandonment - Mark checkouts as abandoned after inactivity threshold
/// 2. Send recovery emails - Fire notifications for scheduled emails in the sequence
/// 3. Expire old recoveries - Clean up expired recovery tokens
/// </summary>
public class AbandonedCheckoutDetectionJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<AbandonedCheckoutSettings> options,
    IRuntimeState runtimeState,
    ILogger<AbandonedCheckoutDetectionJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly AbandonedCheckoutSettings _settings = options.Value;

    /// <summary>So that tests do not have to wait.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(AbandonedCheckoutDetectionJob),
                stoppingToken))
        {
            return;
        }

        // Wait a bit before first run to allow app startup to complete.
        // Cancellation can happen during startup/shutdown transitions, which is expected.
        try
        {
            await Delay(TimeSpan.FromSeconds(30), stoppingToken);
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
                    await Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                var checkInterval = TimeSpan.FromMinutes(Math.Max(5, _settings.CheckIntervalMinutes));

                if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(AbandonedCheckoutDetectionJob)))
                {
                    try
                    {
                        var effectiveSettings = await GetEffectiveSettingsAsync(stoppingToken);
                        checkInterval = TimeSpan.FromMinutes(Math.Max(5, effectiveSettings.CheckIntervalMinutes));
                        var abandonmentThreshold = TimeSpan.FromHours(Math.Max(0.5, effectiveSettings.AbandonmentThresholdHours));
                        var expiryThreshold = TimeSpan.FromDays(Math.Max(1, effectiveSettings.RecoveryExpiryDays));

                        // Check Enabled per store inside RunDetectionCycleAsync so secondary stores still run
                        // even when the default store has abandoned checkout detection disabled.
                        await RunDetectionCycleAsync(abandonmentThreshold, expiryThreshold, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (StoreSettingsUnavailableException ex)
                    {
                        logger.LogWarning(ex, "Skipping this abandoned checkout detection run because the store settings could not be read. Trying again in a minute.");
                        checkInterval = TimeSpan.FromMinutes(1);
                    }
                    catch (Exception ex) when (IsDatabaseNotReadyException(ex))
                    {
                        logger.LogDebug("Database not ready yet, skipping abandoned checkout detection cycle.");
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error in abandoned checkout detection cycle");
                    }
                }

                await Delay(checkInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown
            logger.LogInformation("Abandoned checkout detection stopped");
        }
    }

    internal async Task RunDetectionCycleAsync(
        TimeSpan abandonmentThreshold,
        TimeSpan expiryThreshold,
        CancellationToken ct)
    {
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(AbandonedCheckoutDetectionJob),
            async (sp, _, token) =>
            {
                var storeSettingsService = sp.GetService<IMerchelloStoreSettingsService>();
                var effectiveAbandonment = abandonmentThreshold;
                var effectiveExpiry = expiryThreshold;
                var isEnabled = true;
                var finishedRetentionDays = Math.Clamp(_settings.FinishedRetentionDays, 0, 3650);
                if (storeSettingsService != null)
                {
                    var storeAbandoned = (await storeSettingsService.GetRuntimeSettingsAsync(token)).AbandonedCheckout;
                    isEnabled = storeAbandoned.Enabled;
                    effectiveAbandonment = TimeSpan.FromHours(Math.Max(0.5, storeAbandoned.AbandonmentThresholdHours));
                    effectiveExpiry = TimeSpan.FromDays(Math.Max(1, storeAbandoned.RecoveryExpiryDays));
                    finishedRetentionDays = Math.Clamp(storeAbandoned.FinishedRetentionDays, 0, 3650);
                }

                var service = sp.GetRequiredService<IAbandonedCheckoutService>();
                if (isEnabled)
                {
                    // Isolate each step (DB steps retry SQLite locks locally inside AbandonedCheckoutService)
                    // so a failure in step 3 never triggers an outer whole-store replay of step 2's external emails.
                    try
                    {
                        await service.DetectAbandonedCheckoutsAsync(effectiveAbandonment, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IsDatabaseNotReadyException(ex))
                    {
                        logger.LogError(ex, "Error running abandoned checkout detection step.");
                    }

                    try
                    {
                        await service.SendScheduledRecoveryEmailsAsync(token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IsDatabaseNotReadyException(ex))
                    {
                        logger.LogError(ex, "Error running abandoned checkout recovery emails step.");
                    }

                    try
                    {
                        await service.ExpireOldRecoveriesAsync(effectiveExpiry, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IsDatabaseNotReadyException(ex))
                    {
                        logger.LogError(ex, "Error running abandoned checkout expiry step.");
                    }
                }

                if (finishedRetentionDays > 0)
                {
                    try
                    {
                        await service.PurgeFinishedCheckoutsAsync(TimeSpan.FromDays(finishedRetentionDays), token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IsDatabaseNotReadyException(ex))
                    {
                        logger.LogError(ex, "Error running abandoned checkout retention purge step.");
                    }
                }
            },
            ct);
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task<AbandonedCheckoutSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
        return storeSettingsService == null
            ? _settings
            : (await storeSettingsService.GetRuntimeSettingsAsync(ct)).AbandonedCheckout;
    }
}
