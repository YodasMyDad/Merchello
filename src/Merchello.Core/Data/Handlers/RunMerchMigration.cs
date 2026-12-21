using Merchello.Core.Data.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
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
/// Notification handler that runs Merchello EF Core migrations during Umbraco startup (before Kestrel accepts
/// requests on cold boot and before content routing is marked ready on restarts) and records v1.x-to-v2.x
/// upgrades so the Backoffice Upgrade Assistant can guide administrators through breaking-change checks.
/// Fault-isolated with a bounded timeout so a migration failure or lock issue never skips later startup steps.
/// </summary>
public class RunMerchMigration :
    INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
    INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    internal const string StepName = "RunMerchMigration";

    private readonly IEnumerable<IMerchelloMigrationProvider> _migrationProviders;
    private readonly IOptionsMonitor<ConnectionStrings> _connectionStrings;
    private readonly IRuntimeState _runtimeState;
    private readonly ILogger<RunMerchMigration> _logger;
    private readonly IUpgradeStateStore? _upgradeStateStore;
    private readonly IMerchelloStartupState? _startupState;
    private readonly TimeSpan _migrationTimeout;

    public RunMerchMigration(
        IEnumerable<IMerchelloMigrationProvider> migrationProviders,
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        IRuntimeState runtimeState,
        ILogger<RunMerchMigration> logger,
        IUpgradeStateStore? upgradeStateStore = null,
        IMerchelloStartupState? startupState = null)
        : this(
            migrationProviders,
            connectionStrings,
            runtimeState,
            logger,
            upgradeStateStore,
            startupState,
            StartupStepGuard.DefaultMigrationTimeout)
    {
    }

    internal RunMerchMigration(
        IEnumerable<IMerchelloMigrationProvider> migrationProviders,
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        IRuntimeState runtimeState,
        ILogger<RunMerchMigration> logger,
        IUpgradeStateStore? upgradeStateStore,
        IMerchelloStartupState? startupState,
        TimeSpan migrationTimeout)
    {
        _migrationProviders = migrationProviders;
        _connectionStrings = connectionStrings;
        _runtimeState = runtimeState;
        _logger = logger;
        _upgradeStateStore = upgradeStateStore;
        _startupState = startupState;
        _migrationTimeout = migrationTimeout > TimeSpan.Zero ? migrationTimeout : StartupStepGuard.DefaultMigrationTimeout;
    }

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run)
        {
            _logger.LogDebug("Skipping Merchello migration - Umbraco starting runtime level is {Level}", notification.RuntimeLevel);
            return Task.CompletedTask;
        }

        return ExecuteAsync(cancellationToken);
    }

    public Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken) =>
        ExecuteAsync(cancellationToken);

    private async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (_runtimeState.Level != RuntimeLevel.Run)
        {
            _logger.LogDebug("Skipping Merchello migration - Umbraco runtime level is {Level}", _runtimeState.Level);
            return;
        }

        if (_startupState?.IsStepCompleted(StepName) == true)
        {
            return;
        }

        var ranMigration = false;
        var succeeded = false;

        using (_startupState?.BeginMigration())
        {
            succeeded = await StartupStepGuard.ExecuteAsync(
                StepName,
                async stepCt =>
                {
                    var providerName = _connectionStrings.CurrentValue.ProviderName;
                    var providers = _migrationProviders.ToList();

                    _logger.LogInformation(
                        "Merchello migration: ProviderName={ProviderName}, Available providers: {Providers}",
                        providerName ?? "(null)",
                        providers.Count > 0 ? string.Join(", ", providers.Select(p => p.ProviderName)) : "(none)");

                    if (string.IsNullOrEmpty(providerName))
                    {
                        _logger.LogWarning("Merchello migration: No database provider name configured, skipping migrations");
                        return true;
                    }

                    // Handle SQLite provider name variations
                    var provider = providers.FirstOrDefault(x =>
                        x.ProviderName.Equals(providerName, StringComparison.OrdinalIgnoreCase) ||
                        (x.ProviderName == "Microsoft.Data.Sqlite" && providerName is "Microsoft.Data.SQLite" or "Microsoft.Data.Sqlite"));

                    if (provider is null)
                    {
                        _logger.LogWarning("Merchello migration: No matching provider found for {ProviderName}", providerName);
                        return true;
                    }

                    ranMigration = true;
                    var isV1Upgrade = false;
                    var checkedAppliedMigrations = false;
                    IReadOnlyList<string> appliedBefore = [];

                    try
                    {
                        appliedBefore = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => provider.GetAppliedMigrationsAsync(stepCt),
                            _logger,
                            "MerchelloMigrationInspection",
                            stepCt);
                        checkedAppliedMigrations = true;
                        isV1Upgrade = UpgradeDetectionHelper.IsV1ToV2Upgrade(appliedBefore);
                    }
                    catch (OperationCanceledException) when (stepCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Skipped pre-migration v1 upgrade detection due to inspection error; proceeding with migrations without recording fresh install.");
                    }

                    if (isV1Upgrade)
                    {
                        _logger.LogInformation(
                            "Merchello v1.x -> v2.x upgrade detected (prior migrations: {Migrations}). Recording Upgrade Assistant prompt and pausing automatic unpaid invoice expiration until confirmed.",
                            string.Join(", ", appliedBefore));
                        _upgradeStateStore?.RecordV1UpgradeDetected(appliedBefore);
                    }

                    _logger.LogInformation("Merchello migration: Running migrations using {Provider}", provider.ProviderName);
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => provider.MigrateAsync(stepCt),
                        _logger,
                        "MerchelloMigration",
                        stepCt);

                    if (!isV1Upgrade && checkedAppliedMigrations && appliedBefore.Count == 0)
                    {
                        _upgradeStateStore?.RecordFreshV2Install();
                    }

                    _logger.LogInformation("Merchello migration: Completed successfully");
                    return true;
                },
                _logger,
                cancellationToken,
                _migrationTimeout);

            if (succeeded)
            {
                if (ranMigration)
                {
                    _startupState?.MarkMigrationSucceeded();
                }

                _startupState?.MarkStepCompleted(StepName);
            }
            else
            {
                _startupState?.MarkMigrationFailed();
            }
        }
    }
}
