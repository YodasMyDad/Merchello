using Merchello.Core.Data;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Settings.Handlers;

/// <summary>
/// Logs clear startup warnings when merchant settings linger in appsettings.json while DB-backed
/// store settings are active, or when critical production settings (such as DownloadTokenSecret) are missing.
/// </summary>
public sealed class LogStoreConfigurationDiagnosticsHandler(
    IRuntimeState runtimeState,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IOptions<MerchelloSettings> merchelloOptions,
    IConfiguration configuration,
    IHostEnvironment hostEnvironment,
    ILogger<LogStoreConfigurationDiagnosticsHandler> logger,
    IMerchelloStartupState? startupState = null)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
      INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    private const int MinDownloadSecretLength = 32;
    internal const string StepName = "LogStoreConfigurationDiagnostics";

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

        if (startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        if (startupState?.MigrationFailed == true)
        {
            logger.LogDebug("Skipping Merchello startup configuration diagnostics because migrations did not complete.");
            return;
        }

        var completed = await StartupStepGuard.ExecuteAsync(
            StepName,
            async stepCt =>
            {
                var settings = merchelloOptions.Value;

                if (!hostEnvironment.IsDevelopment() && settings.InstallSeedData)
                {
                    logger.LogWarning(
                        "Merchello:InstallSeedData is enabled in the '{Environment}' environment. Disable InstallSeedData before going live.",
                        hostEnvironment.EnvironmentName);
                }

                bool hasPersistedStore;
                bool hasDigitalProducts;
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    (hasPersistedStore, hasDigitalProducts) = await scope.ExecuteWithContextAsync(async db =>
                    {
                        var persisted = await db.MerchelloStores.AsNoTracking().AnyAsync(stepCt);
                        var digital = await db.RootProducts.AsNoTracking().AnyAsync(pr => pr.IsDigitalProduct, stepCt);
                        return (persisted, digital);
                    });
                    scope.Complete();
                }

                if (hasDigitalProducts &&
                    (string.IsNullOrWhiteSpace(settings.DownloadTokenSecret) ||
                     settings.DownloadTokenSecret.Length < MinDownloadSecretLength))
                {
                    logger.LogWarning(
                        "Merchello digital products exist in the catalog, but Merchello:DownloadTokenSecret is unset or shorter than {MinLength} characters. Configure DownloadTokenSecret via environment variables or User Secrets before accepting digital orders.",
                        MinDownloadSecretLength);
                }

                if (hasPersistedStore)
                {
                    var lingeringKeys = StoreConfigurationDiagnostics.FindConfiguredMerchantSettingKeys(configuration);
                    if (lingeringKeys.Count > 0)
                    {
                        logger.LogWarning(
                            "Merchello merchant settings found in appsettings.json ({Keys}) are ignored because store settings are managed in Umbraco Backoffice (Merchello > Settings). Remove these keys from appsettings.json to avoid confusion.",
                            string.Join(", ", lingeringKeys));
                    }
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
