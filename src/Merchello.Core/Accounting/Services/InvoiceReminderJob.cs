using Merchello.Core.Accounting.Services.Interfaces;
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

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Background service that sends payment reminder and overdue notifications for invoices.
/// Runs daily (configurable) to check for invoices needing reminders.
/// </summary>
public class InvoiceReminderJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<InvoiceReminderSettings> settings,
    IRuntimeState runtimeState,
    ILogger<InvoiceReminderJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly InvoiceReminderSettings _settings = settings.Value;
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(5);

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
                nameof(InvoiceReminderJob),
                stoppingToken))
        {
            return;
        }

        logger.LogInformation("InvoiceReminderJob started, waiting for database to be ready...");

        // Wait for migrations to complete before first check
        try
        {
            await Delay(_initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (seedDataInstallationState.IsInstalling)
            {
                try
                {
                    await Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            var checkInterval = TimeSpan.FromHours(Math.Max(1, _settings.CheckIntervalHours));

            try
            {
                if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(InvoiceReminderJob)))
                {
                    var effectiveSettings = await GetEffectiveSettingsAsync(stoppingToken);
                    checkInterval = TimeSpan.FromHours(Math.Max(1, effectiveSettings.CheckIntervalHours));

                    // Individual DB steps inside InvoiceReminderService handle SQLite lock retries locally;
                    // do not double-wrap external notification delivery in an outer retry loop.
                    await ProcessInvoiceRemindersAsync(effectiveSettings, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (StoreSettingsUnavailableException ex)
            {
                logger.LogWarning(ex, "Skipping this invoice reminder run because the store settings could not be read. Trying again in a minute.");
                checkInterval = TimeSpan.FromMinutes(1);
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug("Database not ready yet, skipping invoice reminder check");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing invoice reminders");
            }

            try
            {
                await Delay(checkInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("InvoiceReminderJob stopped");
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task ProcessInvoiceRemindersAsync(
        InvoiceReminderSettings settings,
        CancellationToken stoppingToken)
    {
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(InvoiceReminderJob),
            async (sp, _, ct) =>
            {
                var storeSettingsService = sp.GetService<IMerchelloStoreSettingsService>();
                var effective = storeSettingsService != null
                    ? (await storeSettingsService.GetRuntimeSettingsAsync(ct)).InvoiceReminders
                    : settings;

                var reminderService = sp.GetRequiredService<IInvoiceReminderService>();
                var result = await reminderService.ProcessRemindersAsync(effective, ct);

                if (result.DueSoonRemindersSent > 0 || result.OverdueRemindersSent > 0)
                {
                    logger.LogInformation(
                        "Invoice reminder job complete: {RemindersSent} due-soon reminders, {OverdueRemindersSent} overdue reminders sent",
                        result.DueSoonRemindersSent, result.OverdueRemindersSent);
                }
            },
            stoppingToken);
    }

    private async Task<InvoiceReminderSettings> GetEffectiveSettingsAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
        return storeSettingsService == null
            ? _settings
            : (await storeSettingsService.GetRuntimeSettingsAsync(ct)).InvoiceReminders;
    }
}
