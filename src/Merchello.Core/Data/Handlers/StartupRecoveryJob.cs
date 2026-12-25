using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Data.Handlers;

/// <summary>
/// Runs Merchello's start-up steps again when the database migrations failed in both start-up passes, for up to an hour.
/// Without this a site whose database was locked or slow during its start has no Merchello tables until the next restart.
/// On a normal start it looks once and stops, without using the database.
/// </summary>
/// <remarks>
/// It repeats the ordinary migration step and nothing else, so a v1 site is still only migrated after its upgrade is recorded.
/// It waits for a migration that is running in this process. Against other processes it relies on the locks of the migration
/// providers, as a normal start does. Requests are not held back meanwhile, see <see cref="StartupRecoveryNotification"/>.
/// </remarks>
public class StartupRecoveryJob(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    IMerchelloStartupState startupState,
    ISeedDataInstallationState seedDataInstallationState,
    ILogger<StartupRecoveryJob> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(1);

    /// <summary>So that tests do not have to wait.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForRunLevelAsync(runtimeState, logger, nameof(StartupRecoveryJob), stoppingToken))
        {
            return;
        }

        var retryDelay = FirstRetryDelay;
        var waited = TimeSpan.Zero;
        try
        {
            while (waited < GiveUpAfter)
            {
                await Delay(retryDelay, stoppingToken);
                waited += retryDelay;
                if (startupState.IsStepCompleted(RunMerchMigration.StepName))
                {
                    return;
                }

                if (!startupState.MigrationFailed || startupState.IsMigrating || seedDataInstallationState.IsInstalling)
                {
                    continue;
                }

                await RunStartupStepsAsync(stoppingToken);
                if (startupState.IsStepCompleted(RunMerchMigration.StepName))
                {
                    logger.LogInformation("Merchello's database migrations succeeded after an earlier failure, and the start-up steps that need them have run.");

                    // The later steps get a second try as well, as in a normal start. Steps that are done do nothing.
                    await Delay(FirstRetryDelay, stoppingToken);
                    await RunStartupStepsAsync(stoppingToken);
                    return;
                }

                retryDelay = retryDelay * 2 < MaximumRetryDelay ? retryDelay * 2 : MaximumRetryDelay;
                if (waited < GiveUpAfter)
                {
                    logger.LogError(
                        "Merchello's database migrations failed again, so the store does not work yet. Trying again in {Seconds} seconds. The errors above have the cause.",
                        (int)retryDelay.TotalSeconds);
                }
            }

            if (startupState.MigrationFailed)
            {
                logger.LogCritical(
                    "Merchello's database migrations kept failing for {Minutes} minutes and are not tried again, so the store does not work. Solve the cause in the errors above, for example a database that is locked, full or read only, and then restart the site.",
                    (int)waited.TotalMinutes);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The site stops.
        }
    }

    /// <summary>
    /// Runs Merchello's own handlers of <see cref="UmbracoApplicationStartedNotification"/> in their registered order. That
    /// is the pass that Merchello already uses to repeat steps: each handler skips a step that is done. Merchello.uSync is a
    /// package of its own, so it is found by name: it imports the files that uSync's start-up import had to leave out.
    /// </summary>
    private async Task RunStartupStepsAsync(CancellationToken cancellationToken)
    {
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var steps = scope.ServiceProvider
            .GetServices<INotificationAsyncHandler<UmbracoApplicationStartedNotification>>()
            .Where(x => x.GetType().Assembly.GetName().Name is "Merchello" or "Merchello.Core" or "Merchello.uSync");

        foreach (var step in steps)
        {
            try
            {
                await step.HandleAsync(new StartupRecoveryNotification(), cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Merchello start-up step {Step} failed.", step.GetType().Name);
            }
        }
    }
}
