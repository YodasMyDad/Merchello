using Merchello.Core.Data;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Composers;

/// <summary>
/// Ensures required Merchello data types exist when the application starts.
/// Uses Umbraco's own DataType service, so it runs even if Merchello EF Core migrations failed.
/// </summary>
public class InitializeMerchelloDataTypesHandler(
    MerchelloDataTypeInitializer initializer,
    ILogger<InitializeMerchelloDataTypesHandler> logger,
    IRuntimeState runtimeState,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string StepName = "InitializeMerchelloDataTypes";

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run)
        {
            logger.LogDebug("Skipping DataType initialization - Umbraco starting runtime level is {Level}", notification.RuntimeLevel);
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
            logger.LogDebug("Skipping DataType initialization - Umbraco runtime level is {Level}", runtimeState.Level);
            return;
        }

        if (startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                var dataTypeKey = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => initializer.EnsureProductDescriptionDataTypeExistsAsync(stepCt),
                    logger,
                    StepName,
                    stepCt);
                logger.LogInformation("Merchello DataTypes initialized. Product Description DataType: {Key}", dataTypeKey);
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
