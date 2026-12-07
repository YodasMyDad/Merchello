using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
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
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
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

                if (upgradeStateStore?.IsLegacyUnpaidInvoiceExpirationPaused() == true)
                {
                    if (!_loggedUpgradePause)
                    {
                        logger.LogWarning(
                            "UnpaidInvoiceExpirationJob is paused because a Merchello v1 -> v2 upgrade was detected. Confirm legacy unpaid checkout invoice handling in the Backoffice Upgrade Assistant to resume.");
                        _loggedUpgradePause = true;
                    }

                    await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
                    continue;
                }

                _loggedUpgradePause = false;

                var effectiveSettings = await GetEffectiveSettingsAsync(stoppingToken);
                var checkInterval = TimeSpan.FromMinutes(Math.Max(5, effectiveSettings.UnpaidInvoiceExpirationIntervalMinutes));

                if (effectiveSettings.UnpaidInvoiceExpirationHours > 0 &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(UnpaidInvoiceExpirationJob)))
                {
                    var maxAge = TimeSpan.FromHours(effectiveSettings.UnpaidInvoiceExpirationHours);
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => RunExpirationCycleAsync(maxAge, stoppingToken),
                        logger,
                        "unpaid checkout invoice expiration cycle",
                        stoppingToken);
                }

                await Task.Delay(checkInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Unpaid checkout invoice expiration job stopped.");
        }
    }

    private async Task RunExpirationCycleAsync(TimeSpan maxAge, CancellationToken ct)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var expirationService = scope.ServiceProvider.GetRequiredService<IUnpaidInvoiceExpirationService>();
            await expirationService.ExpireUnpaidCheckoutInvoicesAsync(maxAge, ct);
        }
        catch (Exception ex) when (HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in unpaid checkout invoice expiration cycle.");
        }
    }

    private async Task<CheckoutSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
            if (storeSettingsService == null)
            {
                return _settings;
            }

            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            return runtime.Checkout;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to resolve runtime CheckoutSettings for UnpaidInvoiceExpirationJob; falling back to appsettings.");
            return _settings;
        }
    }
}
