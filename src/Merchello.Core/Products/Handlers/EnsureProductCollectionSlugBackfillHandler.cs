using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Products.Handlers;

/// <summary>
/// One-time idempotent startup backfill populating unique URL slugs on existing
/// <c>ProductCollection</c> rows upgraded from earlier schema versions.
/// </summary>
public class EnsureProductCollectionSlugBackfillHandler(
    IServiceProvider serviceProvider,
    IKeyValueService keyValueService,
    ILogger<EnsureProductCollectionSlugBackfillHandler> logger,
    IRuntimeState runtimeState,
    ISeedDataInstallationState? seedDataInstallationState = null,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string BackfillStateKey = "Merchello.Catalog.CollectionSlugBackfill.v1";
    internal const string StepName = "EnsureProductCollectionSlugBackfill";

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run)
        {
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
            return;
        }

        if (seedDataInstallationState?.IsInstalling == true)
        {
            logger.LogDebug("Skipping collection slug backfill while seed data installation is in progress.");
            return;
        }

        if (startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        if (startupState?.MigrationFailed == true)
        {
            logger.LogWarning("Skipping collection slug backfill because Merchello database migrations did not complete.");
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                var alreadyDone = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => Task.FromResult(keyValueService.GetValue(BackfillStateKey) == "done"),
                    logger,
                    "ReadCollectionSlugBackfillState",
                    stepCt);
                if (alreadyDone)
                {
                    return true;
                }

                using var scope = serviceProvider.CreateScope();
                var collectionService = scope.ServiceProvider.GetService<IProductCollectionService>();
                if (collectionService == null)
                {
                    return true;
                }

                var updated = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => collectionService.BackfillMissingSlugsAsync(stepCt),
                    logger,
                    "BackfillProductCollectionSlugs",
                    stepCt);

                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () =>
                    {
                        keyValueService.SetValue(BackfillStateKey, "done");
                        return Task.CompletedTask;
                    },
                    logger,
                    "WriteCollectionSlugBackfillState",
                    stepCt);

                if (updated > 0)
                {
                    logger.LogInformation("Backfilled URL slugs for {Count} existing product collection(s).", updated);
                }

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
