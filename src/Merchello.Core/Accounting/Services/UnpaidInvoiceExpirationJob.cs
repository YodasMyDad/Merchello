using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Background job that periodically expires stale unpaid pre-payment checkout ghost invoices
/// and releases their reserved stock so abandoned payment sessions do not lock inventory indefinitely.
/// </summary>
public class UnpaidInvoiceExpirationJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<CheckoutSettings> options,
    IRuntimeState runtimeState,
    ILogger<UnpaidInvoiceExpirationJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null,
    IUpgradeStateStore? upgradeStateStore = null) : BackgroundService
{
    private readonly CheckoutSettings _settings = options.Value;
    private bool _loggedUpgradePause;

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
                nameof(UnpaidInvoiceExpirationJob),
                stoppingToken))
        {
            return;
        }

        try
        {
            await Delay(TimeSpan.FromSeconds(45), stoppingToken);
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

                if (upgradeStateStore?.IsLegacyUnpaidInvoiceExpirationPaused() == true)
                {
                    if (!_loggedUpgradePause)
                    {
                        logger.LogWarning(
                            "UnpaidInvoiceExpirationJob is paused because a Merchello v1 -> v2 upgrade was detected. Confirm legacy unpaid checkout invoice handling in the Backoffice Upgrade Assistant to resume.");
                        _loggedUpgradePause = true;
                    }

                    await Delay(TimeSpan.FromMinutes(1), stoppingToken);
                    continue;
                }

                _loggedUpgradePause = false;

                var checkInterval = TimeSpan.FromMinutes(Math.Max(5, _settings.UnpaidInvoiceExpirationIntervalMinutes));

                if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(UnpaidInvoiceExpirationJob)))
                {
                    try
                    {
                        var effectiveSettings = await GetEffectiveSettingsAsync(stoppingToken);
                        checkInterval = TimeSpan.FromMinutes(Math.Max(5, effectiveSettings.UnpaidInvoiceExpirationIntervalMinutes));

                        var maxAge = effectiveSettings.UnpaidInvoiceExpirationHours > 0
                            ? TimeSpan.FromHours(effectiveSettings.UnpaidInvoiceExpirationHours)
                            : TimeSpan.FromHours(Math.Max(1, _settings.UnpaidInvoiceExpirationHours));

                        // Evaluate UnpaidInvoiceExpirationHours per active store inside RunExpirationCycleAsync
                        // so secondary stores still expire ghost invoices when the default store sets hours = 0.
                        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => RunExpirationCycleAsync(maxAge, stoppingToken),
                            logger,
                            "unpaid checkout invoice expiration cycle",
                            stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (StoreSettingsUnavailableException ex)
                    {
                        logger.LogWarning(ex, "Skipping this unpaid invoice expiration run because the store settings could not be read. Trying again in a minute.");
                        checkInterval = TimeSpan.FromMinutes(1);
                    }
                    catch (Exception ex) when (IsDatabaseNotReadyException(ex))
                    {
                        logger.LogDebug("Database not ready yet, skipping unpaid checkout invoice expiration cycle.");
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error in unpaid checkout invoice expiration cycle.");
                    }
                }

                await Delay(checkInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Unpaid checkout invoice expiration job stopped.");
        }
    }

    private async Task RunExpirationCycleAsync(TimeSpan maxAge, CancellationToken ct)
    {
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(UnpaidInvoiceExpirationJob),
            async (sp, _, token) =>
            {
                var storeSettingsService = sp.GetService<IMerchelloStoreSettingsService>();
                var effectiveMaxAge = maxAge;
                if (storeSettingsService != null)
                {
                    var hours = (await storeSettingsService.GetRuntimeSettingsAsync(token)).Checkout.UnpaidInvoiceExpirationHours;
                    if (hours <= 0)
                    {
                        return;
                    }

                    effectiveMaxAge = TimeSpan.FromHours(hours);
                }

                var expirationService = sp.GetRequiredService<IUnpaidInvoiceExpirationService>();
                await expirationService.ExpireUnpaidCheckoutInvoicesAsync(effectiveMaxAge, token);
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

    private async Task<CheckoutSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
        return storeSettingsService == null
            ? _settings
            : (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Checkout;
    }
}
