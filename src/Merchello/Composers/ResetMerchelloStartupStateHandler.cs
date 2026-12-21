using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Composers;

/// <summary>
/// Resets per-boot Merchello startup completion flags when Umbraco stops or performs an in-process restart
/// (such as transitioning out of the interactive web installer into RuntimeLevel.Run).
/// </summary>
public sealed class ResetMerchelloStartupStateHandler(
    IMerchelloStartupState startupState,
    ILogger<ResetMerchelloStartupStateHandler> logger)
    : INotificationAsyncHandler<UmbracoApplicationStoppingNotification>
{
    public Task HandleAsync(UmbracoApplicationStoppingNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            startupState.Reset();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to reset Merchello startup state on application stopping.");
        }

        return Task.CompletedTask;
    }
}
