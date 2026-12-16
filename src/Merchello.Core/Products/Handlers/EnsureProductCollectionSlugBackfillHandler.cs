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
    ISeedDataInstallationState? seedDataInstallationState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string BackfillStateKey = "Merchello.Catalog.CollectionSlugBackfill.v1";

    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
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

        try
        {
            if (keyValueService.GetValue(BackfillStateKey) == "done")
            {
                return;
            }

            using var scope = serviceProvider.CreateScope();
            var collectionService = scope.ServiceProvider.GetService<IProductCollectionService>();
            if (collectionService == null)
            {
                return;
            }

            var updated = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                () => collectionService.BackfillMissingSlugsAsync(cancellationToken),
                logger,
                "BackfillProductCollectionSlugs",
                cancellationToken);

            keyValueService.SetValue(BackfillStateKey, "done");
            if (updated > 0)
            {
                logger.LogInformation("Backfilled URL slugs for {Count} existing product collection(s).", updated);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to backfill URL slugs for existing product collections.");
        }
    }
}
