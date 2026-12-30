using Merchello.Core.Data.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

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
    private readonly IEFCoreScopeProvider<MerchelloDbContext>? _scopeProvider;

    /// <summary>
    /// Only a safety net: each provider has its own limit for its migrations, which is longer for some of them. This one has
    /// to be longer than all of those.
    /// </summary>
    internal static readonly TimeSpan DefaultStepTimeout = TimeSpan.FromMinutes(65);

    private readonly TimeSpan _migrationTimeout;

    /// <summary>After how long this step gives up.</summary>
    internal TimeSpan TimeLimit => _migrationTimeout;

    public RunMerchMigration(
        IEnumerable<IMerchelloMigrationProvider> migrationProviders,
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        IRuntimeState runtimeState,
        ILogger<RunMerchMigration> logger,
        IUpgradeStateStore? upgradeStateStore,
        IMerchelloStartupState? startupState,
        IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider)
        : this(
            migrationProviders,
            connectionStrings,
            runtimeState,
            logger,
            upgradeStateStore,
            startupState,
            DefaultStepTimeout,
            scopeProvider)
    {
    }

    /// <summary>Kept for code that constructs this handler. The container uses the other constructor.</summary>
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
            (IEFCoreScopeProvider<MerchelloDbContext>?)null)
    {
    }

    internal RunMerchMigration(
        IEnumerable<IMerchelloMigrationProvider> migrationProviders,
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        IRuntimeState runtimeState,
        ILogger<RunMerchMigration> logger,
        IUpgradeStateStore? upgradeStateStore,
        IMerchelloStartupState? startupState,
        TimeSpan migrationTimeout,
        IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider = null)
    {
        _migrationProviders = migrationProviders;
        _connectionStrings = connectionStrings;
        _runtimeState = runtimeState;
        _logger = logger;
        _upgradeStateStore = upgradeStateStore;
        _startupState = startupState;
        _scopeProvider = scopeProvider;
        _migrationTimeout = migrationTimeout > TimeSpan.Zero ? migrationTimeout : DefaultStepTimeout;
    }

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run)
        {
            _logger.LogDebug("Skipping Merchello migration - Umbraco starting runtime level is {Level}", notification.RuntimeLevel);
            return Task.CompletedTask;
        }

        return ExecuteAsync(holdRequests: true, cancellationToken);
    }

    public Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken) =>
        ExecuteAsync(holdRequests: notification is not StartupRecoveryNotification, cancellationToken);

    private async Task ExecuteAsync(bool holdRequests, CancellationToken cancellationToken)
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

        using (holdRequests ? _startupState?.BeginMigration() : null)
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

                    // The migrations themselves remove the proof that this was a v1 site. So when the history cannot be read, or
                    // the detected upgrade cannot be saved, this step fails before it changes anything and is tried again.
                    // Otherwise the job that cancels old unpaid invoices would run without the pause that protects them.
                    var appliedBefore = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => provider.GetAppliedMigrationsAsync(stepCt),
                        _logger,
                        "MerchelloMigrationInspection",
                        stepCt);

                    // A new site also starts with the v1 migrations, so its history looks like this when it was stopped halfway.
                    var looksLikeV1 = UpgradeDetectionHelper.IsV1ToV2Upgrade(appliedBefore) ||
                                      UnfinishedUpgradeHelper.HasUnfinishedV2Baseline(appliedBefore);
                    var isV1Upgrade = looksLikeV1 && !await IsStoreEmptyAsync(stepCt);

                    if (isV1Upgrade)
                    {
                        _logger.LogInformation(
                            "Merchello v1.x -> v2.x upgrade detected (prior migrations: {Migrations}). Recording Upgrade Assistant prompt and pausing automatic unpaid invoice expiration until confirmed.",
                            string.Join(", ", appliedBefore));
                        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () =>
                            {
                                _upgradeStateStore?.RecordV1UpgradeDetected(appliedBefore);
                                return Task.CompletedTask;
                            },
                            _logger,
                            "MerchelloUpgradeDetection",
                            stepCt);
                    }

                    _logger.LogInformation("Merchello migration: Running migrations using {Provider}", provider.ProviderName);
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => provider.MigrateAsync(stepCt),
                        _logger,
                        "MerchelloMigration",
                        stepCt);

                    if (!isV1Upgrade && (appliedBefore.Count == 0 || looksLikeV1))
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

    /// <summary>
    /// Tells a v1 site, or its interrupted upgrade, from the interrupted first start of a new site. A new site has no rows at
    /// all, because nothing writes to the tables before the migrations are done. So these are all kinds of data that a shop
    /// can begin with, not only orders. The tables are from the first v1 migration, and only whether they have rows is asked,
    /// so this also works halfway through the migrations.
    /// </summary>
    private async Task<bool> IsStoreEmptyAsync(CancellationToken cancellationToken)
    {
        if (_scopeProvider is null)
        {
            return false;
        }

        return await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
            async () =>
            {
                using var scope = _scopeProvider.CreateScope();
                var hasData = await scope.ExecuteWithContextAsync(async db =>
                    await HasRowsAsync(db.MerchelloStores) ||
                    await HasRowsAsync(db.RootProducts) ||
                    await HasRowsAsync(db.Warehouses) ||
                    await HasRowsAsync(db.Suppliers) ||
                    await HasRowsAsync(db.Invoices) ||
                    await HasRowsAsync(db.Customers) ||
                    await HasRowsAsync(db.TaxGroups) ||
                    await HasRowsAsync(db.ProviderConfigurations) ||
                    await HasRowsAsync(db.EmailConfigurations) ||
                    await HasRowsAsync(db.Discounts));
                scope.Complete();
                return !hasData;
            },
            _logger,
            "MerchelloUpgradeDataCheck",
            cancellationToken);

        Task<bool> HasRowsAsync<T>(IQueryable<T> table) where T : class =>
            table.IgnoreQueryFilters().AnyAsync(cancellationToken);
    }
}
