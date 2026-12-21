using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Returns.Handlers;

/// <summary>
/// Ensures default return reasons exist on application startup for each active store when empty.
/// Idempotent, SQLite lock-retry safe, bounded by timeout, and skips during seed data installation or non-Run levels.
/// </summary>
public class EnsureDefaultReturnReasonsHandler(
    IServiceProvider serviceProvider,
    ILogger<EnsureDefaultReturnReasonsHandler> logger,
    IRuntimeState runtimeState,
    ISeedDataInstallationState? seedDataInstallationState = null,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string StepName = "EnsureDefaultReturnReasons";

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run)
        {
            logger.LogDebug("Skipping default return reasons setup - Umbraco starting runtime level is {Level}", notification.RuntimeLevel);
            return Task.CompletedTask;
        }

        return ExecuteAsync(cancellationToken);
    }

    public Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken) =>
        ExecuteAsync(cancellationToken);

    private async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (runtimeState.Level != RuntimeLevel.Run)
        {
            logger.LogDebug("Skipping default return reasons setup - Umbraco runtime level is {Level}", runtimeState.Level);
            return;
        }

        if (seedDataInstallationState?.IsInstalling == true)
        {
            logger.LogDebug("Skipping default return reasons setup while seed data installation is in progress.");
            return;
        }

        if (startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        if (startupState?.MigrationFailed == true)
        {
            logger.LogWarning("Skipping default return reasons setup because Merchello database migrations did not complete.");
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                using var scope = serviceProvider.CreateScope();
                var returnService = scope.ServiceProvider.GetRequiredService<IReturnService>();
                var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
                var storeContext = scope.ServiceProvider.GetService<IStoreContext>();

                if (multiStoreService != null && storeContext != null)
                {
                    var stores = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => multiStoreService.GetAllStoresAsync(includeInactive: true, stepCt),
                        logger,
                        "EnsureDefaultReturnReasons(GetStores)",
                        stepCt);

                    if (stores.Count > 0)
                    {
                        foreach (var store in stores)
                        {
                            using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
                            {
                                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                                    () => returnService.EnsureDefaultReturnReasonsAsync(stepCt),
                                    logger,
                                    $"EnsureDefaultReturnReasons({store.StoreKey})",
                                    stepCt);
                            }
                        }

                        logger.LogInformation("Default return reasons verified across {StoreCount} store(s).", stores.Count);
                        return true;
                    }
                }

                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => returnService.EnsureDefaultReturnReasonsAsync(stepCt),
                    logger,
                    StepName,
                    stepCt);
                logger.LogInformation("Default return reasons verified.");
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
