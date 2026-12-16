using Merchello.Core.Returns.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Returns.Handlers;

/// <summary>
/// Ensures default return reasons exist on application startup when the table is empty.
/// Idempotent and skips if Umbraco is not at <see cref="RuntimeLevel.Run"/>.
/// </summary>
public class EnsureDefaultReturnReasonsHandler(
    IServiceProvider serviceProvider,
    ILogger<EnsureDefaultReturnReasonsHandler> logger,
    IRuntimeState runtimeState)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
    {
        if (runtimeState.Level != RuntimeLevel.Run)
        {
            logger.LogDebug("Skipping default return reasons setup - Umbraco runtime level is {Level}", runtimeState.Level);
            return;
        }

        try
        {
            using var scope = serviceProvider.CreateScope();
            var returnService = scope.ServiceProvider.GetRequiredService<IReturnService>();
            await returnService.EnsureDefaultReturnReasonsAsync(cancellationToken);
            logger.LogDebug("Default return reasons verified.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to ensure default return reasons exist.");
        }
    }
}
