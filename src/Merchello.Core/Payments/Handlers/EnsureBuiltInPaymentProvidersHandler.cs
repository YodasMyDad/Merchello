using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Payments.Handlers;

/// <summary>
/// Ensures built-in payment providers (like Manual Payment) exist and are enabled on application startup.
/// Runs on every startup to guarantee core payment functionality is always available.
/// </summary>
public class EnsureBuiltInPaymentProvidersHandler(
    IServiceProvider serviceProvider,
    ILogger<EnsureBuiltInPaymentProvidersHandler> logger,
    IRuntimeState runtimeState,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string StepName = "EnsureBuiltInPaymentProviders";

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run)
        {
            logger.LogDebug("Skipping payment providers setup - Umbraco starting runtime level is {Level}", notification.RuntimeLevel);
            return Task.CompletedTask;
        }

        return ExecuteAsync(cancellationToken);
    }

    public Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken) =>
        ExecuteAsync(cancellationToken);

    private async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        // Skip if Umbraco isn't fully installed/running (tables won't exist yet)
        if (runtimeState.Level != RuntimeLevel.Run)
        {
            logger.LogDebug("Skipping payment providers setup - Umbraco runtime level is {Level}", runtimeState.Level);
            return;
        }

        if (startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        if (startupState?.MigrationFailed == true)
        {
            logger.LogWarning("Skipping built-in payment providers setup because Merchello database migrations did not complete.");
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    async () =>
                    {
                        using var scope = serviceProvider.CreateScope();
                        var providerManager = scope.ServiceProvider.GetRequiredService<IPaymentProviderManager>();
                        await providerManager.EnsureBuiltInProvidersAsync(stepCt);
                    },
                    logger,
                    StepName,
                    stepCt);

                logger.LogInformation("Built-in payment providers verified.");
                return true;
            },
            logger,
            cancellationToken);

        if (completed)
        {
            startupState?.MarkStepCompleted(StepName);
        }
    }
}
