using Merchello.Core.Shared.Services.Interfaces;
using Merchello.uSync.Models;
using Merchello.uSync.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;
using uSync.BackOffice;

namespace Merchello.uSync.Handlers;

/// <summary>
/// Hooks uSync Export and Import completion notifications to automatically synchronize
/// Merchello store configurations alongside Umbraco CMS schema files (P6.1).
/// Resolves scoped <see cref="IMerchelloUSyncService"/> per invocation via <see cref="IServiceScopeFactory"/>
/// to avoid captive scoped dependencies when dispatched from root notification handlers.
/// Never rethrows so uSync CMS operations remain resilient.
/// </summary>
public sealed class MerchelloUSyncLifecycleHandler(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<MerchelloUSyncOptions> options,
    ILogger<MerchelloUSyncLifecycleHandler> logger,
    IMerchelloStartupState? startupState = null) :
    INotificationAsyncHandler<uSyncExportCompletedNotification>,
    INotificationAsyncHandler<uSyncImportCompletedNotification>
{
    public async Task HandleAsync(uSyncExportCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        try
        {
            // uSync's ExportOnFirstBoot can fire during Umbraco startup before RunMerchMigration creates merchelloStores.
            if (startupState is { MigrationCompleted: false })
            {
                logger.LogDebug(
                    "Skipping Merchello uSync export after uSyncExportCompletedNotification because Merchello database migrations have not completed yet.");
                return;
            }

            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var uSyncService = scope.ServiceProvider.GetRequiredService<IMerchelloUSyncService>();
            var summary = await uSyncService.ExportToFolderAsync(ct: cancellationToken);
            logger.LogInformation(
                "Merchello uSync exported configuration for {StoreCount} store(s) to {Folder}.",
                summary.StoresProcessed,
                summary.FolderPath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merchello uSync export failed after uSyncExportCompletedNotification.");
        }
    }

    public async Task HandleAsync(uSyncImportCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        try
        {
            if (startupState is { MigrationCompleted: false })
            {
                logger.LogDebug(
                    "Skipping Merchello uSync import after uSyncImportCompletedNotification because Merchello database migrations have not completed yet.");
                return;
            }

            await using var scope = serviceScopeFactory.CreateAsyncScope();
            var uSyncService = scope.ServiceProvider.GetRequiredService<IMerchelloUSyncService>();
            var summary = await uSyncService.ImportFromFolderAsync(ct: cancellationToken);
            logger.LogInformation(
                "Merchello uSync imported configuration for {StoreCount} store(s) from {Folder}.",
                summary.StoresProcessed,
                summary.FolderPath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merchello uSync import failed after uSyncImportCompletedNotification.");
        }
    }
}
