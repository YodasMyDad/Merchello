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
    ISeedDataInstallationState? seedDataInstallationState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string BackfillStateKey = "Merchello.Catalog.VendorTagsBackfill.v1";

    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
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

        try
        {
            if (keyValueService.GetValue(BackfillStateKey) == "done")
            {
                return;
            }

            using var scope = serviceProvider.CreateScope();
            var catalogOps = scope.ServiceProvider.GetService<IProductCatalogOpsService>();
            if (catalogOps == null)
            {
                return;
            }

            var updated = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                () => catalogOps.BackfillVendorAndTagsFromExtendedDataAsync(cancellationToken),
                logger,
                "BackfillProductVendorAndTags",
                cancellationToken);

            keyValueService.SetValue(BackfillStateKey, "done");
            if (updated > 0)
            {
                logger.LogInformation("Backfilled first-class Vendor/Tags from ExtendedData on {Count} product(s).", updated);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to backfill product vendor and tags from ExtendedData.");
        }
    }
}
