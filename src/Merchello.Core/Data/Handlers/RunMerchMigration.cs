using Merchello.Core.Data.Interfaces;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Data.Handlers;

/// <summary>
/// Notification handler that runs Merchello EF Core migrations on Umbraco application startup.
/// Selects the correct migration provider based on the configured database provider and records
/// v1.x-to-v2.x upgrades so the Backoffice Upgrade Assistant can guide administrators through
/// breaking-change checks and remediation.
/// </summary>
public class RunMerchMigration(
    IEnumerable<IMerchelloMigrationProvider> migrationProviders,
    IOptionsMonitor<ConnectionStrings> connectionStrings,
    IRuntimeState runtimeState,
    ILogger<RunMerchMigration> logger,
    IUpgradeStateStore? upgradeStateStore = null)
    : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
    {
        if (runtimeState.Level != RuntimeLevel.Run)
        {
            logger.LogDebug("Skipping Merchello migration - Umbraco runtime level is {Level}", runtimeState.Level);
            return;
        }

        var providerName = connectionStrings.CurrentValue.ProviderName;
        var providers = migrationProviders.ToList();

        logger.LogInformation("Merchello migration: ProviderName={ProviderName}, Available providers: {Providers}",
            providerName ?? "(null)",
            providers.Count > 0 ? string.Join(", ", providers.Select(p => p.ProviderName)) : "(none)");

        if (string.IsNullOrEmpty(providerName))
        {
            logger.LogWarning("Merchello migration: No database provider name configured, skipping migrations");
            return;
        }

        // Handle SQLite provider name variations
        var provider = providers.FirstOrDefault(x =>
            x.ProviderName.Equals(providerName, StringComparison.OrdinalIgnoreCase) ||
            (x.ProviderName == "Microsoft.Data.Sqlite" && providerName is "Microsoft.Data.SQLite" or "Microsoft.Data.Sqlite"));

        if (provider is not null)
        {
            var isV1Upgrade = false;
            var checkedAppliedMigrations = false;
            IReadOnlyList<string> appliedBefore = [];
            try
            {
                appliedBefore = await provider.GetAppliedMigrationsAsync(cancellationToken);
                checkedAppliedMigrations = true;
                isV1Upgrade = UpgradeDetectionHelper.IsV1ToV2Upgrade(appliedBefore);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Skipped pre-migration v1 upgrade detection due to inspection error; proceeding with migrations without recording fresh install.");
            }

            if (isV1Upgrade)
            {
                logger.LogInformation(
                    "Merchello v1.x -> v2.x upgrade detected (prior migrations: {Migrations}). Recording Upgrade Assistant prompt and pausing automatic unpaid invoice expiration until confirmed.",
                    string.Join(", ", appliedBefore));
                upgradeStateStore?.RecordV1UpgradeDetected(appliedBefore);
            }

            logger.LogInformation("Merchello migration: Running migrations using {Provider}", provider.ProviderName);
            await provider.MigrateAsync(cancellationToken);
            if (!isV1Upgrade && checkedAppliedMigrations && appliedBefore.Count == 0)
            {
                upgradeStateStore?.RecordFreshV2Install();
            }

            logger.LogInformation("Merchello migration: Completed successfully");
        }
        else
        {
            logger.LogWarning("Merchello migration: No matching provider found for {ProviderName}", providerName);
        }
    }
}

