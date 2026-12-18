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
/// Idempotent, SQLite lock-retry safe, and skips during seed data installation or non-Run levels.
/// </summary>
public class EnsureDefaultReturnReasonsHandler(
    IServiceProvider serviceProvider,
    ILogger<EnsureDefaultReturnReasonsHandler> logger,
    IRuntimeState runtimeState,
    ISeedDataInstallationState? seedDataInstallationState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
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

        try
        {
            using var scope = serviceProvider.CreateScope();
            var returnService = scope.ServiceProvider.GetRequiredService<IReturnService>();
            var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
            var storeContext = scope.ServiceProvider.GetService<IStoreContext>();

            if (multiStoreService != null && storeContext != null)
            {
                var stores = await multiStoreService.GetAllStoresAsync(includeInactive: true, cancellationToken);
                if (stores.Count > 0)
                {
                    foreach (var store in stores)
                    {
                        using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
                        {
                            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                                () => returnService.EnsureDefaultReturnReasonsAsync(cancellationToken),
                                logger,
                                $"EnsureDefaultReturnReasons({store.StoreKey})",
                                cancellationToken);
                        }
                    }

                    logger.LogInformation("Default return reasons verified across {StoreCount} store(s).", stores.Count);
                    return;
                }
            }

            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                () => returnService.EnsureDefaultReturnReasonsAsync(cancellationToken),
                logger,
                "EnsureDefaultReturnReasons",
                cancellationToken);
            logger.LogInformation("Default return reasons verified.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to ensure default return reasons exist.");
        }
    }
}
