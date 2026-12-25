using Merchello.Core.Shared.Services.Interfaces;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Migrations.Upgrade;
using uSync.BackOffice;
using uSync.BackOffice.Boot;
using uSync.BackOffice.Configuration;
using uSync.Core;

namespace Merchello.uSync.Handlers;

/// <summary>
/// Hooks uSync Export, Report and Import completion notifications to automatically synchronize
/// Merchello store configurations alongside Umbraco CMS schema files (P6.1).
/// Resolves scoped <see cref="IMerchelloUSyncService"/> per invocation via <see cref="IServiceScopeFactory"/>
/// to avoid captive scoped dependencies when dispatched from root notification handlers.
/// Never rethrows so uSync CMS operations remain resilient. Instead it adds a row per store to uSync's own result list,
/// and keeps the failures for <see cref="HealthChecks.MerchelloUSyncHealthCheck"/>.
/// An import at start-up only happens when it cannot overwrite settings, or when the site asks for it with
/// <see cref="MerchelloUSyncOptions.ImportAtStartup"/>.
/// </summary>
public sealed class MerchelloUSyncLifecycleHandler(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<MerchelloUSyncOptions> options,
    ILogger<MerchelloUSyncLifecycleHandler> logger,
    IMerchelloStartupState? startupState = null,
    MerchelloUSyncImportStatus? importStatus = null) :
    INotificationAsyncHandler<uSyncExportCompletedNotification>,
    INotificationAsyncHandler<uSyncReportCompletedNotification>,
    INotificationAsyncHandler<uSyncImportCompletedNotification>,
    INotificationAsyncHandler<UmbracoApplicationStartingNotification>,
    INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    private const string ResultGroup = "Merchello store configuration";

    private const string DatabaseNotReadyError =
        "Merchello's store configuration was not imported, because Merchello's database tables were not ready. " +
        "Look for a failed Merchello migration in the Umbraco log.";

    private const string WaitingForDatabase = " Merchello tries the migration again for an hour, and handles the files when it succeeds.";

    /// <summary>The name of uSync's start-up run in Umbraco's list of long-running operations.</summary>
    private const string StartupOperationType = "uSync:Startup";

    private readonly MerchelloUSyncImportStatus _importStatus = importStatus ?? CreateStartedStatus();

    private static MerchelloUSyncImportStatus CreateStartedStatus()
    {
        var status = new MerchelloUSyncImportStatus();
        status.MarkStarted();
        return status;
    }

    private bool IsDatabaseReady => startupState is not { MigrationCompleted: false };

    public async Task HandleAsync(uSyncExportCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        try
        {
            // uSync's ExportOnFirstBoot can fire during Umbraco startup before RunMerchMigration creates merchelloStores.
            if (!IsDatabaseReady)
            {
                logger.LogInformation(
                    "Merchello uSync did not export: Merchello's database tables were not ready yet during start-up.");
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
            AddResults(notification, [CreateResult(
                false,
                "Merchello",
                ChangeType.Fail,
                $"Merchello's store configuration was not exported ({ex.GetType().Name}). The Umbraco log has the details.")]);
        }
    }

    public async Task HandleAsync(uSyncReportCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !IsDatabaseReady)
        {
            return;
        }

        try
        {
            var summary = await RunAsync((service, ct) => service.ReportFromFolderAsync(ct: ct), "checked", cancellationToken);
            AddResults(notification, summary.Files.Select(x => CreateFileResult(x, ChangeType.WillChange)).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merchello uSync report failed after uSyncReportCompletedNotification.");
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
            var startupImport = await GetStartupImportAsync();
            if (startupImport != MerchelloUSyncStartupImport.None && _importStatus.HasStarted)
            {
                // uSync's background start-up is still running. This can be its import, but also one that a person asked
                // for in the meantime, and that person must see what happened.
                AddResults(notification, await HandleStartupImportAsync(startupImport, cancellationToken));
                return;
            }

            if (startupImport != MerchelloUSyncStartupImport.None)
            {
                // Merchello has no tables yet when uSync imports at start-up, so this waits for
                // UmbracoApplicationStartedNotification. Requesting it first and checking the start second means that one of
                // the two handlers always sees it, also when uSync imports on a background thread.
                _importStatus.RequestStartupImport(startupImport);
                if (_importStatus.HasStarted)
                {
                    await HandleStartupImportAsync(_importStatus.TakeStartupImport(), cancellationToken);
                }

                return;
            }

            AddResults(notification, IsDatabaseReady
                ? await ImportAsync(cancellationToken)
                : [CreateResult(false, ResultGroup, ChangeType.ImportFail, DatabaseNotReadyError)]);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merchello uSync import failed after uSyncImportCompletedNotification.");
        }
    }

    public Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken cancellationToken)
    {
        _importStatus.MarkStarting();
        return Task.CompletedTask;
    }

    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            _importStatus.MarkStarted();
            await HandleStartupImportAsync(_importStatus.TakeStartupImport(), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merchello uSync import failed after start-up.");
        }
    }

    /// <summary>
    /// Returns None for an import that a person or the uSync command line asked for: those come in as a request to a site
    /// that has started. uSync does not say which kind of import it was.
    /// </summary>
    private async Task<MerchelloUSyncStartupImport> GetStartupImportAsync()
    {
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (!_importStatus.HasStarted)
        {
            // uSync saves the state of this migration when the first-boot import is done.
            return services.GetService<IKeyValueService>() is { } keyValueService &&
                   string.IsNullOrEmpty(keyValueService.GetValue(new Upgrader(new FirstBootMigrationPlan()).StateValueKey))
                ? MerchelloUSyncStartupImport.FirstBoot
                : MerchelloUSyncStartupImport.EveryStart;
        }

        // With these settings uSync's start-up import can still run after the site has started.
        if (services.GetService<ISyncConfigService>()?.Settings is not { } settings ||
            (!settings.BackgroundStartup && settings.ProcessingMode != SyncProcessingMode.Background))
        {
            return MerchelloUSyncStartupImport.None;
        }

        try
        {
            var running = await services.GetRequiredService<ILongRunningOperationService>()
                .GetByTypeAsync(StartupOperationType, 0, 1, [LongRunningOperationStatus.Enqueued, LongRunningOperationStatus.Running]);
            return running.Total > 0 ? MerchelloUSyncStartupImport.EveryStart : MerchelloUSyncStartupImport.None;
        }
        catch (Exception ex)
        {
            // Not knowing it must not overwrite settings.
            logger.LogError(ex, "Merchello uSync could not find out whether uSync is importing at start-up.");
            return MerchelloUSyncStartupImport.EveryStart;
        }
    }

    /// <summary>
    /// A start-up import must not overwrite settings that somebody changed in the Backoffice, unless the site asks for it.
    /// Returns the rows for uSync's result list.
    /// </summary>
    private async Task<List<uSyncAction>> HandleStartupImportAsync(
        MerchelloUSyncStartupImport startupImport,
        CancellationToken cancellationToken)
    {
        if (startupImport == MerchelloUSyncStartupImport.None || !options.Value.Enabled)
        {
            return [];
        }

        var isWanted = startupImport.HasFlag(MerchelloUSyncStartupImport.EveryStart) && options.Value.ImportAtStartup;
        var isFirstBoot = startupImport.HasFlag(MerchelloUSyncStartupImport.FirstBoot);
        if (!IsDatabaseReady)
        {
            // StartupRecoveryJob repeats the start-up pass when the tables exist, and that pass takes the request again
            _importStatus.RequestStartupImport(startupImport);
            if (isWanted || isFirstBoot)
            {
                const string error = DatabaseNotReadyError + WaitingForDatabase;
                logger.LogError(error);
                _importStatus.SetImported([new MerchelloUSyncFileResult { FileName = ResultGroup, Error = error }]);
            }

            return [CreateResult(false, ResultGroup, ChangeType.ImportFail, DatabaseNotReadyError)];
        }

        if (isWanted || (isFirstBoot && !await IsSetUpAsync(cancellationToken)))
        {
            return await ImportAsync(cancellationToken);
        }

        var summary = await RunAsync((service, ct) => service.ReportFromFolderAsync(ct: ct), "checked", cancellationToken);
        var files = summary.Files.Where(x => !x.Success || x.HasChanges).Select(x => x.FileName).ToList();
        var skipped = files.Count == 0 ? MerchelloUSyncStartupImport.None
            : isFirstBoot ? MerchelloUSyncStartupImport.FirstBoot
            : MerchelloUSyncStartupImport.EveryStart;
        _importStatus.SetSkipped(skipped);
        if (skipped == MerchelloUSyncStartupImport.None)
        {
            return summary.Files.Select(x => CreateFileResult(x, ChangeType.Information)).ToList();
        }

        logger.LogWarning("{Explanation} Files: {Files}.", MerchelloUSyncSkippedImport.Explain(skipped), string.Join(", ", files));
        return
        [
            CreateResult(
                false,
                ResultGroup,
                ChangeType.Information,
                "Not imported, because uSync's start-up import is still running. Try again when it has finished.")
        ];
    }

    private async Task<bool> IsSetUpAsync(CancellationToken cancellationToken)
    {
        await using var scope = serviceScopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MerchelloUSyncSetupDetector>().IsSetUpAsync(cancellationToken);
    }

    private async Task<List<uSyncAction>> ImportAsync(CancellationToken cancellationToken)
    {
        var summary = await RunAsync((service, ct) => service.ImportFromFolderAsync(ct: ct), "imported", cancellationToken);
        var failures = summary.Files.Where(x => !x.Success).ToList();
        _importStatus.SetImported(failures);
        foreach (var failure in failures)
        {
            logger.LogError("Merchello uSync import: {Error}", failure.Error);
        }

        foreach (var file in summary.Files)
        {
            foreach (var warning in file.Diff?.Warnings ?? [])
            {
                logger.LogWarning("Merchello uSync import of {File}: {Warning}", file.FileName, warning);
            }
        }

        logger.LogInformation(
            "Merchello uSync imported configuration for {StoreCount} store(s) from {Folder}. Failed files: {FailedCount}.",
            summary.StoresProcessed,
            summary.FolderPath,
            failures.Count);

        return summary.Files.Select(x => CreateFileResult(x, ChangeType.Information)).ToList();
    }

    /// <summary>Runs an import or report, and returns a failure of the whole run as a failed row.</summary>
    private async Task<MerchelloUSyncRunSummary> RunAsync(
        Func<IMerchelloUSyncService, CancellationToken, Task<MerchelloUSyncRunSummary>> run,
        string verb,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = serviceScopeFactory.CreateAsyncScope();
            return await run(scope.ServiceProvider.GetRequiredService<IMerchelloUSyncService>(), cancellationToken);
        }
        catch (MerchelloUSyncException ex)
        {
            return ex.Summary;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merchello's store configuration was not {Action}.", verb);
            return new MerchelloUSyncRunSummary
            {
                Files =
                [
                    new MerchelloUSyncFileResult
                    {
                        FileName = ResultGroup,
                        Error = $"Merchello's store configuration was not {verb} ({ex.GetType().Name}). The Umbraco log has the details."
                    }
                ]
            };
        }
    }

    /// <summary>
    /// uSync's Backoffice offers to import a single row again for the change types Create, Update and Import. That cannot
    /// work without a uSync handler, so <paramref name="changeType"/> must be another one.
    /// </summary>
    private static uSyncAction CreateFileResult(MerchelloUSyncFileResult file, ChangeType changeType)
    {
        if (!file.Success)
        {
            return CreateResult(false, file.FileName, ChangeType.ImportFail, file.Error!);
        }

        var warnings = file.Diff is { Warnings.Count: > 0 } diff ? $". Warning: {string.Join(" ", diff.Warnings)}" : string.Empty;
        return file.HasChanges
            ? CreateResult(true, file.FileName, changeType, $"{file.Diff!.CreateCount} created, {file.Diff.UpdateCount} updated{warnings}")
            : CreateResult(true, file.FileName, ChangeType.NoChange, $"No changes{warnings}");
    }

    private static uSyncAction CreateResult(bool success, string name, ChangeType change, string message)
    {
        var action = uSyncAction.SetAction(success, name, ResultGroup, change, message);
        action.HandlerAlias = "merchelloStoreConfigHandler";
        return action;
    }

    /// <summary>
    /// uSync shows the list it passed to the notification, also in the Backoffice, so the rows go into that same list.
    /// </summary>
    private static void AddResults(uSyncBulkNotification notification, IReadOnlyCollection<uSyncAction> results)
    {
        if (notification.Actions is ICollection<uSyncAction> { IsReadOnly: false } actions)
        {
            foreach (var result in results)
            {
                actions.Add(result);
            }
        }
        else
        {
            notification.Actions = [.. notification.Actions, .. results];
        }
    }
}
