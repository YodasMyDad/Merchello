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
/// One-time idempotent startup backfill promoting legacy ExtendedData Vendor/Tags into
/// first-class <c>ProductRoot.Vendor</c> and normalized <c>ProductTag</c>/<c>ProductRootTag</c> tables.
/// </summary>
public class EnsureProductVendorAndTagsBackfillHandler(
    IServiceProvider serviceProvider,
    IKeyValueService keyValueService,
    ILogger<EnsureProductVendorAndTagsBackfillHandler> logger,
    IRuntimeState runtimeState,
    ISeedDataInstallationState? seedDataInstallationState = null,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string BackfillStateKey = "Merchello.Catalog.VendorTagsBackfill.v1";
    internal const string StepName = "EnsureProductVendorAndTagsBackfill";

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
            logger.LogDebug("Skipping product vendor/tags backfill while seed data installation is in progress.");
            return;
        }

        if (startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        if (startupState?.MigrationFailed == true)
        {
            logger.LogWarning("Skipping product vendor/tags backfill because Merchello database migrations did not complete.");
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                var alreadyDone = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => Task.FromResult(keyValueService.GetValue(BackfillStateKey) == "done"),
                    logger,
                    "ReadProductVendorAndTagsBackfillState",
                    stepCt);
                if (alreadyDone)
                {
                    return true;
                }

                using var scope = serviceProvider.CreateScope();
                var catalogOps = scope.ServiceProvider.GetService<IProductCatalogOpsService>();
                if (catalogOps == null)
                {
                    return true;
                }

                var updated = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => catalogOps.BackfillVendorAndTagsFromExtendedDataAsync(stepCt),
                    logger,
                    "BackfillProductVendorAndTags",
                    stepCt);

                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () =>
                    {
                        keyValueService.SetValue(BackfillStateKey, "done");
                        return Task.CompletedTask;
                    },
                    logger,
                    "WriteProductVendorAndTagsBackfillState",
                    stepCt);

                if (updated > 0)
                {
                    logger.LogInformation("Backfilled first-class Vendor/Tags from ExtendedData on {Count} product(s).", updated);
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
