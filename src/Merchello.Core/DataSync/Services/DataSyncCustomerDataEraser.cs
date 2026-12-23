using System.Runtime.CompilerServices;
using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Removes one customer from DataSync, for an erasure and for a hard delete by staff. Not for reverting an import, which
/// is an undo.
/// </summary>
/// <remarks>
/// <para>
/// A file that holds the customer is deleted as a whole, also when it holds other customers. It is a working copy: the
/// merchant has the original of an import, and can export again. Deleting starts with removing the path from the database,
/// so nobody can download the file any more. If it is open, <see cref="IDataSyncService.DeleteUnusedLocalFilesAsync"/>
/// deletes it later.
/// </para>
/// <para>
/// A file that is not on this server says nothing about the customer. It gets a mark (<see cref="DataSyncErasureMarks"/>),
/// and the server that has it checks it before it is used. An import that waits for confirmation or in the queue is never
/// cleared without proof. An address that can also be someone else's is not proof: staff are told, and nothing changes.
/// </para>
/// <para>
/// Locks: a batch of an import first locks its records and then its run. So nothing here locks a run together with
/// records or issues, and nothing at all is locked in the transaction that removes the customer. A session comes before
/// its run, as when staff confirm an import.
/// </para>
/// <para>
/// Every stored file is read once per call. To remove many customers at once, use one subject with all their addresses.
/// </para>
/// </remarks>
internal sealed class DataSyncCustomerDataEraser(
    IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
    IDataSyncArtifactService? artifactService,
    IDataProtectionProvider? dataProtection,
    DataSyncErasureSubject subject,
    ILogger logger)
{
    private const int ChunkSize = 500;

    // Longer than the work after a removal normally takes. Doing it twice does no harm.
    private static readonly TimeSpan PendingMinAge = TimeSpan.FromMinutes(10);

    // The path, and what to call it if its name says nothing.
    private readonly Dictionary<string, string> _filesToDelete = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, DataSyncEntityType> _runningImports = [];
    private readonly HashSet<Guid> _runsWithCustomer = [];
    private readonly HashSet<Guid> _runsWithoutCustomer = [];
    private readonly HashSet<string> _possibleHolders = [];
    private readonly HashSet<string> _erasedHolders = [];
    private readonly string? _mark = DataSyncErasureMarks.Create(dataProtection, subject.Emails);
    private Guid? _pendingId;

    /// <summary>
    /// What staff have to know or do. Filled by <see cref="EraseAsync"/>.
    /// </summary>
    public List<string> Warnings { get; } = [];

    /// <summary>
    /// Files that are still there, without the name that they were uploaded with. Filled by <see cref="EraseAsync"/>.
    /// </summary>
    public List<string> RemainingFiles { get; } = [];

    /// <summary>
    /// First step, in the transaction that erases or deletes the customer: only notes that the rest has to follow. The
    /// caller saves.
    /// </summary>
    public void AddPending(MerchelloDbContext db)
    {
        if (DataSyncPendingErasures.Create(dataProtection, subject, _mark) is { } pending)
        {
            _pendingId = pending.Id;
            db.DataSyncSessions.Add(pending);
        }
    }

    /// <summary>
    /// Second step, after the commit. It never throws, and it must not be cancelled.
    /// </summary>
    public async Task EraseAsync()
    {
        // First: what a running import stores after this has no values of the customer, and what it stored before is found below.
        var isComplete = await TryAsync(MarkRunningImportsAsync);
        isComplete &= await TryAsync(StopRunningExportsAsync);
        isComplete &= await TryAsync(EraseStoredValuesAsync);

        // Older versions kept values from the file in presets and finished runs. Do not wait for the next clean-up.
        isComplete &= await TryAsync(() => DataSyncStoredDataCleaner.CleanAsync(scopeProvider, CancellationToken.None));
        if (artifactService != null)
        {
            isComplete &= await TryAsync(ScanFilesAsync);
        }

        await DeleteFilesAsync();
        if (isComplete)
        {
            // From here a starting import relies on the marks alone.
            isComplete = await TryAsync(RemovePendingAsync);
        }

        AddRunningImportWarnings();
        _possibleHolders.ExceptWith(_erasedHolders);
        if (_possibleHolders.Count > 0)
        {
            Warnings.Add(
                $"These may hold this customer, but the address in them can also be read as someone else's, so nothing was changed: {string.Join(", ", _possibleHolders)}. " +
                "Please check them yourself.");
        }

        if (!isComplete)
        {
            Warnings.Add(_pendingId != null
                ? "Not everything about this customer could be removed from imports and exports now. Merchello tries again within 6 hours."
                : "Not everything about this customer could be removed from imports and exports. Delete old files in the DataSync folder, or wait until they expire.");
        }
    }

    /// <summary>
    /// Finishes what a server could not finish, for example because it stopped.
    /// </summary>
    [CrossStoreQuery("A customer has no store, so their data is removed from the imports and exports of every store.")]
    public static async Task ResumePendingAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IDataSyncArtifactService artifactService,
        IDataProtectionProvider? dataProtection,
        ILogger logger,
        CancellationToken ct)
    {
        var newest = DateTime.UtcNow - PendingMinAge;
        List<DataSyncSession> pending;
        using (var scope = scopeProvider.CreateScope())
        {
            pending = await scope.ExecuteWithContextAsync(db => db.DataSyncSessions.AsNoTracking()
                .Where(s => s.SourceAdapterAlias == DataSyncPendingErasures.Alias && s.DateCreatedUtc < newest)
                .ToListAsync(ct));
            scope.Complete();
        }

        foreach (var row in pending)
        {
            if (DataSyncPendingErasures.ReadSubject(dataProtection, row) is not { } subject)
            {
                logger.LogWarning(
                    "Removing a customer from imports and exports was interrupted, and this server cannot read which customer. Do the servers share their data protection keys? ({Id})",
                    row.Id);
                continue;
            }

            var eraser = new DataSyncCustomerDataEraser(scopeProvider, artifactService, dataProtection, subject, logger) { _pendingId = row.Id };
            await eraser.EraseAsync();
            logger.LogWarning(
                "Removing customer {CustomerId} from imports and exports was interrupted, and is now repeated. {Warnings}",
                subject.CustomerIds.LastOrDefault(), string.Join(" ", eraser.Warnings));
        }
    }

    /// <summary>
    /// Removes what was stored from the session's file. The caller deletes the file.
    /// </summary>
    internal static void ClearSession(DataSyncSession session)
    {
        session.ArtifactFilePath = null;
        session.HeadersJson = null;
        session.ColumnMappingsJson = null;
        session.CellOverridesJson = null;
        session.LastValidationJson = null;
        session.DryRunPreviewJson = null;
        session.TransformsJson = null;
        session.OptionsJson = null;
        session.FileHealthJson = null;
    }

    /// <summary>
    /// Removes the run's files and the values it was started with. The caller deletes the files that this returns.
    /// </summary>
    internal static List<string> ClearRun(DataSyncRun run)
    {
        // A running import still needs its marks, for what it saves at the end.
        run.OptionsJson = run.Direction == DataSyncDirection.Export
            ? DataSyncErasureMarks.Remove(run.OptionsJson)
            : run.Status == DataSyncRunStatus.Running ? DataSyncErasureMarks.KeepOnlyMarks(run.OptionsJson) : null;
        return DataSyncService.ClearFilePaths(run);
    }

    /// <summary>
    /// Locks the sessions and then the runs, and only then reads them. The runs of these sessions are included, so an
    /// upload that was confirmed a moment ago is not missed.
    /// </summary>
    internal static async Task<(List<DataSyncSession> Sessions, List<DataSyncRun> Runs)> LockAsync(
        MerchelloDbContext db,
        IEnumerable<Guid> sessionIds,
        IEnumerable<Guid> runIds,
        CancellationToken ct)
    {
        List<DataSyncSession> sessions = [];
        Dictionary<Guid, DataSyncRun> runs = [];
        List<List<Guid>> sessionChunks = [.. sessionIds.Distinct().Order().Chunk(ChunkSize).Select(c => c.ToList())];
        foreach (var ids in sessionChunks)
        {
            var query = db.DataSyncSessions.Where(s => ids.Contains(s.Id));
            await query.ExecuteUpdateAsync(s => s.SetProperty(x => x.FileSizeBytes, x => x.FileSizeBytes), ct); // Changes nothing.
            sessions.AddRange(await query.ToListAsync(ct));
        }

        foreach (var ids in sessionChunks)
        {
            await LockRunsAsync(db.DataSyncRuns.Where(r => r.SessionId != null && ids.Contains(r.SessionId.Value)));
        }

        foreach (var ids in runIds.Distinct().Order().Chunk(ChunkSize).Select(c => c.ToList()))
        {
            await LockRunsAsync(db.DataSyncRuns.Where(r => ids.Contains(r.Id)));
        }

        return (sessions, [.. runs.Values]);

        async Task LockRunsAsync(IQueryable<DataSyncRun> query)
        {
            await query.ExecuteUpdateAsync(s => s.SetProperty(x => x.CancelRequested, x => x.CancelRequested), ct); // Changes nothing.
            foreach (var run in await query.ToListAsync(ct))
            {
                runs[run.Id] = run;
            }
        }
    }

    internal static async IAsyncEnumerable<string> ReadLinesAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            // UTF-16 text without a byte order mark reads as text with a NUL after every character.
            yield return line.Replace("\0", string.Empty, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Any import can hold the customer, because staff may have picked the wrong kind. The import itself knows if it does.
    /// An import that starts after this checks its file against the pending row.
    /// </summary>
    [CrossStoreQuery("A customer has no store, so the running imports of every store are marked.")]
    private async Task MarkRunningImportsAsync()
    {
        var running = await ReadAsync(db => db.DataSyncRuns
            .Where(r => r.Status == DataSyncRunStatus.Running && r.Direction == DataSyncDirection.Import)
            .Select(r => new { r.Id, r.EntityType })
            .ToListAsync());
        foreach (var run in running)
        {
            // It waits for an import that is saving, and the import's next save waits for this and then finds the mark.
            var isRunning = await WriteAsync(async db =>
            {
                var (_, runs) = await LockAsync(db, [], [run.Id], CancellationToken.None);
                if (runs is not [{ Status: DataSyncRunStatus.Running } locked])
                {
                    return false; // Ended a moment ago. What it saved is found like that of any other.
                }

                if (_mark != null)
                {
                    locked.OptionsJson = DataSyncErasureMarks.Add(locked.OptionsJson, [_mark]);
                    await db.SaveChangesAsync();
                }

                return true;
            });
            if (isRunning)
            {
                _runningImports[run.Id] = run.EntityType;
            }
        }
    }

    /// <summary>
    /// The file of a running export can already hold the customer. The export then ends without a file.
    /// </summary>
    [CrossStoreQuery("A customer has no store, so the running exports of every store are stopped.")]
    private async Task StopRunningExportsAsync() =>
        await WriteAsync(db => db.DataSyncRuns
            .Where(r => r.Status == DataSyncRunStatus.Running && r.Direction == DataSyncDirection.Export &&
                        (r.EntityType == DataSyncEntityType.Customers ||
                         r.EntityType == DataSyncEntityType.Orders ||
                         r.EntityType == DataSyncEntityType.Reviews))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.CancelRequested, true)
                .SetProperty(r => r.StageMessage, DataSyncService.ExportStoppedByErasureMessage)));

    [CrossStoreQuery("A customer has no store, so their data is removed from the imports and exports of every store.")]
    private async Task EraseStoredValuesAsync()
    {
        var runIds = new HashSet<Guid>();
        var records = new Dictionary<Guid, DataSyncRunRecord>();
        foreach (var ids in subject.CustomerIds.Concat(subject.RelatedEntityIds).Distinct().Chunk(ChunkSize).Select(c => c.ToList()))
        {
            foreach (var record in await ReadAsync(db => db.DataSyncRunRecords.AsNoTracking()
                         .Where(r => ids.Contains(r.EntityId) &&
                                     (r.EntityKind == "Customer" || r.EntityKind == "Invoice" || r.EntityKind == "ProductReview"))
                         .ToListAsync()))
            {
                records[record.Id] = record;
            }
        }

        // SQL finds "jo@example.com" in "maryjo@example.com" too. HoldsCustomer decides.
        var sessionIds = new HashSet<Guid>();
        foreach (var email in CustomerPrivacyService.BuildEmailSearchVariants(subject.Emails))
        {
            foreach (var record in await ReadAsync(db => db.DataSyncRunRecords.AsNoTracking()
                         .Where(r => r.ExternalKey != null && r.ExternalKey.ToLower().Contains(email))
                         .ToListAsync()))
            {
                if (HoldsCustomer(DescribeRun(record.RunId), record.ExternalKey))
                {
                    records[record.Id] = record;
                }
            }

            var issues = await ReadAsync(db => db.DataSyncIssues
                .Where(i => (i.EntityKey != null && i.EntityKey.ToLower().Contains(email)) ||
                            (i.RawValue != null && i.RawValue.ToLower().Contains(email)) ||
                            (i.SuggestedValue != null && i.SuggestedValue.ToLower().Contains(email)) ||
                            i.Message.ToLower().Contains(email))
                .Select(i => new { i.RunId, i.EntityKey, i.RawValue, i.SuggestedValue, i.Message })
                .ToListAsync());
            runIds.UnionWith(issues
                .Where(i => HoldsCustomer(DescribeRun(i.RunId), i.EntityKey, i.RawValue, i.SuggestedValue, i.Message))
                .Select(i => i.RunId));

            var runs = await ReadAsync(db => db.DataSyncRuns
                .Where(r => (r.OptionsJson != null && r.OptionsJson.ToLower().Contains(email)) ||
                            (r.ErrorMessage != null && r.ErrorMessage.ToLower().Contains(email)) ||
                            (r.StageMessage != null && r.StageMessage.ToLower().Contains(email)) ||
                            (r.InputFileName != null && r.InputFileName.ToLower().Contains(email)))
                .Select(r => new { r.Id, r.OptionsJson, r.ErrorMessage, r.StageMessage, r.InputFileName })
                .ToListAsync());
            runIds.UnionWith(runs
                .Where(r => HoldsCustomer(DescribeRun(r.Id), r.OptionsJson, r.ErrorMessage, r.StageMessage, r.InputFileName))
                .Select(r => r.Id));

            var sessions = await ReadAsync(db => db.DataSyncSessions
                .Where(s => (s.ColumnMappingsJson != null && s.ColumnMappingsJson.ToLower().Contains(email)) ||
                            (s.HeadersJson != null && s.HeadersJson.ToLower().Contains(email)) ||
                            (s.CellOverridesJson != null && s.CellOverridesJson.ToLower().Contains(email)) ||
                            (s.LastValidationJson != null && s.LastValidationJson.ToLower().Contains(email)) ||
                            (s.DryRunPreviewJson != null && s.DryRunPreviewJson.ToLower().Contains(email)) ||
                            (s.OriginalFileName != null && s.OriginalFileName.ToLower().Contains(email)))
                .Select(s => new
                {
                    s.Id, s.EntityType, s.DateCreatedUtc,
                    s.ColumnMappingsJson, s.HeadersJson, s.CellOverridesJson, s.LastValidationJson, s.DryRunPreviewJson, s.OriginalFileName
                })
                .ToListAsync());
            sessionIds.UnionWith(sessions
                .Where(s => HoldsCustomer(
                    DescribeUpload(s.EntityType, s.DateCreatedUtc),
                    s.ColumnMappingsJson, s.HeadersJson, s.CellOverridesJson, s.LastValidationJson, s.DryRunPreviewJson, s.OriginalFileName))
                .Select(s => s.Id));

            // A preset has no sample values, but a file without a header row makes its first customer the column names.
            var presets = await ReadAsync(db => db.DataSyncMappingPresets.AsNoTracking()
                .Where(p => p.ColumnMappingsJson.ToLower().Contains(email) || p.Name.ToLower().Contains(email))
                .ToListAsync());
            foreach (var preset in presets.Where(p => HoldsCustomer($"import preset {p.Id}", p.ColumnMappingsJson, p.Name)))
            {
                await ErasePresetAsync(preset.Id);
            }
        }

        // One record at a time: two locked records and an import that needs both in the other order would block each other.
        foreach (var record in records.Values)
        {
            await EraseRecordAsync(record);
        }

        runIds.UnionWith(records.Values.Select(r => r.RunId));
        await EraseSessionsAndRunsAsync(sessionIds, runIds);
    }

    private async Task EraseRecordAsync(DataSyncRunRecord record)
    {
        var isCustomer = record.EntityKind == "Customer" && subject.CustomerIds.Contains(record.EntityId);
        var key = isCustomer ? subject.ReplacementKey : Redact(record.ExternalKey);
        await WriteAsync(db =>
        {
            var stored = db.DataSyncRunRecords.Where(r => r.Id == record.Id);
            return isCustomer && key == null
                ? stored.ExecuteDeleteAsync()
                : stored.ExecuteUpdateAsync(s => s.SetProperty(r => r.ExternalKey, key));
        });
    }

    [CrossStoreQuery("A customer has no store, so their data is removed from the presets of every store.")]
    private async Task ErasePresetAsync(Guid presetId) =>
        await WriteAsync(async db =>
        {
            if (await db.DataSyncMappingPresets.FirstOrDefaultAsync(p => p.Id == presetId) is not { } preset)
            {
                return 0;
            }

            preset.ColumnMappingsJson = Redact(DataSyncStoredMappings.StripMappings(preset.ColumnMappingsJson)) ?? "[]";
            if (Redact(preset.Name) is { } name && name != preset.Name)
            {
                // Names are unique per kind of import.
                var suffix = $" {preset.Id:N}"[..9];
                preset.Name = $"{(name.Length > 191 ? name[..191] : name)}{suffix}";
            }

            return await db.SaveChangesAsync();
        });

    private void AddRunningImportWarnings()
    {
        foreach (var (id, entityType) in _runningImports)
        {
            var isProven = _runsWithCustomer.Contains(id);
            if (!isProven && _runsWithoutCustomer.Contains(id))
            {
                continue;
            }

            var holds = isProven ? "holds" : "may hold";
            Warnings.Add(
                $"An import of {entityType.ToString().ToLowerInvariant()} was running and {holds} this customer. " +
                $"It may have created the customer again. When run {id} has finished, search for the customer and remove them again if they are there.");
        }
    }

    private enum FileState
    {
        HoldsCustomer,
        MayHoldCustomer,
        Clean,
        NotHere,
        Unreadable
    }

    private sealed record FileUse(string Path, Guid? SessionId, Guid? RunId, bool IsWaiting, string Description);

    [CrossStoreQuery("A customer has no store, so the files of every store are checked.")]
    private async Task ScanFilesAsync()
    {
        if (subject.Emails.Count == 0)
        {
            return;
        }

        // Every upload is checked, because staff may have picked the wrong kind of import. Only these exports hold customers.
        var sessions = await ReadAsync(db => db.DataSyncSessions
            .Where(s => s.ArtifactFilePath != null)
            .Select(s => new { s.Id, s.Status, s.ArtifactFilePath, s.EntityType, s.DateCreatedUtc })
            .ToListAsync());
        var runs = await ReadAsync(db => db.DataSyncRuns
            .Where(r => r.InputFilePath != null || r.ErrorReportFilePath != null ||
                        (r.OutputFilePath != null &&
                         (r.EntityType == DataSyncEntityType.Customers ||
                          r.EntityType == DataSyncEntityType.Orders ||
                          r.EntityType == DataSyncEntityType.Reviews)))
            .Select(r => new { r.Id, r.Status, r.InputFilePath, r.OutputFilePath, r.ErrorReportFilePath })
            .ToListAsync());
        List<FileUse> files =
        [
            .. sessions.Select(s => new FileUse(
                s.ArtifactFilePath!, s.Id, null, s.Status != DataSyncSessionStatus.Committed, DescribeUpload(s.EntityType, s.DateCreatedUtc))),
            .. runs.SelectMany(r => new[] { r.InputFilePath, r.OutputFilePath, r.ErrorReportFilePath }
                .OfType<string>()
                .Select(path => new FileUse(path, null, r.Id, !DataSyncStoredDataCleaner.HasEnded(r.Status), DescribeRun(r.Id))))
        ];

        List<FileUse> withCustomer = [];
        List<FileUse> toCheckLater = [];
        var missingFiles = 0;
        foreach (var file in files.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            var state = _filesToDelete.ContainsKey(file.Key) ? FileState.HoldsCustomer : await ReadFileAsync(file.Key);
            var isWaiting = file.Any(f => f.IsWaiting);
            switch (state)
            {
                case FileState.Clean:
                    _runsWithoutCustomer.UnionWith(file.Select(f => f.RunId).OfType<Guid>());
                    break;
                case FileState.MayHoldCustomer:
                    // The import then says so at the end.
                    _possibleHolders.UnionWith(file.Select(f => f.Description));
                    toCheckLater.AddRange(file.Where(f => f.IsWaiting));
                    break;
                case FileState.NotHere when _mark != null || isWaiting:
                    missingFiles++;
                    toCheckLater.AddRange(file);
                    break;
                case FileState.Unreadable when isWaiting:
                    Warnings.Add(
                        $"DataSync artifact '{DescribeFile(file.Key, file.First().Description)}' could not be read, and an import still needs it. " +
                        "Merchello checks it before the import starts, and deletes it if it holds this customer.");
                    toCheckLater.AddRange(file);
                    break;
                case FileState.Unreadable:
                    Warnings.Add(
                        $"DataSync artifact '{DescribeFile(file.Key, file.First().Description)}' could not be read, so it was deleted without checking whether it holds this customer.");
                    withCustomer.AddRange(file);
                    break;
                default:
                    withCustomer.AddRange(file);
                    break;
            }
        }

        if (missingFiles > 0)
        {
            Warnings.Add(
                $"{missingFiles} import or export file(s) are not on this server, so they could not be checked for this customer. " +
                "If another server has them, it checks them before anyone uses them, within 6 hours at the latest, and deletes those that hold this customer. " +
                "An import that waits for one of those then needs a new upload.");
        }

        // Reading the files took time. An upload may have been confirmed since, and an import may have started.
        var waitingRuns = files.Where(f => f.IsWaiting).Select(f => f.RunId).OfType<Guid>().ToHashSet();
        await MarkForLaterCheckAsync(toCheckLater, waitingRuns);
        await EraseSessionsAndRunsAsync(
            withCustomer.Select(u => u.SessionId).OfType<Guid>(), withCustomer.Select(u => u.RunId).OfType<Guid>(), waitingRuns);
    }

    private async Task MarkForLaterCheckAsync(List<FileUse> uses, HashSet<Guid> waitingRuns)
    {
        if (uses.Count == 0)
        {
            return;
        }

        var (started, cleared) = await WriteAsync(async db =>
        {
            var (sessions, runs) = await LockAsync(
                db, uses.Select(u => u.SessionId).OfType<Guid>(), uses.Select(u => u.RunId).OfType<Guid>(), CancellationToken.None);

            // This import started with a file that its server could not check either.
            var startedUnchecked = runs
                .Where(r => r.Status == DataSyncRunStatus.Running && r.Direction == DataSyncDirection.Import && r.InputFilePath != null &&
                            (_mark == null || DataSyncErasureMarks.Read(r.OptionsJson).Contains(_mark)))
                .ToList();
            foreach (var session in sessions.Where(s => _mark != null && s.ArtifactFilePath != null))
            {
                session.TransformsJson = DataSyncErasureMarks.Add(session.TransformsJson, [_mark!]);
            }

            foreach (var run in runs.Where(r => _mark != null && (HasFile(r) || r.Status == DataSyncRunStatus.Running)))
            {
                run.OptionsJson = DataSyncErasureMarks.Add(run.OptionsJson, [_mark!]);
            }

            await db.SaveChangesAsync();
            return (startedUnchecked, runs.Where(r => WasClearedByItsOwnCheck(r, waitingRuns)).ToList());
        });
        foreach (var run in started)
        {
            _runningImports.TryAdd(run.Id, run.EntityType);
        }

        cleared.ForEach(AddClearedImportWarning);
    }

    private static bool HasFile(DataSyncRun run) =>
        run.InputFilePath != null || run.OutputFilePath != null || run.ErrorReportFilePath != null;

    /// <summary>
    /// It started while the files were read, found the customer in its file and stopped.
    /// </summary>
    private bool WasClearedByItsOwnCheck(DataSyncRun run, IReadOnlySet<Guid> waitingRuns) =>
        run.Direction == DataSyncDirection.Import && run.InputFilePath == null &&
        waitingRuns.Contains(run.Id) && !_runningImports.ContainsKey(run.Id) && !_runsWithCustomer.Contains(run.Id);

    private void AddClearedImportWarning(DataSyncRun run) =>
        Warnings.Add(
            $"An import of {run.EntityType.ToString().ToLowerInvariant()} was waiting in the queue and held this customer, so its file was deleted. " +
            $"Run {run.Id} will fail. Upload the file again without this customer.");

    [CrossStoreQuery("A customer has no store, so their data is removed from the imports and exports of every store.")]
    private async Task EraseSessionsAndRunsAsync(
        IEnumerable<Guid> sessionIds,
        IEnumerable<Guid> runIds,
        IReadOnlySet<Guid>? waitingRuns = null)
    {
        var allRunIds = runIds.ToHashSet();
        var allSessionIds = sessionIds.ToHashSet();
        foreach (var ids in allRunIds.Chunk(ChunkSize).Select(c => c.ToList()).ToList())
        {
            allSessionIds.UnionWith(await ReadAsync(db => db.DataSyncRuns
                .Where(r => ids.Contains(r.Id) && r.SessionId != null)
                .Select(r => r.SessionId!.Value)
                .ToListAsync()));
        }

        if (allRunIds.Count == 0 && allSessionIds.Count == 0)
        {
            return;
        }

        var (runs, uploads, files, warnings) = await WriteAsync(async db =>
        {
            Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
            List<string> warnings = [];
            var (sessions, runs) = await LockAsync(db, allSessionIds, allRunIds, CancellationToken.None);
            foreach (var session in sessions)
            {
                if (!string.IsNullOrWhiteSpace(session.ArtifactFilePath))
                {
                    files[session.ArtifactFilePath] = DescribeUpload(session.EntityType, session.DateCreatedUtc);
                    if (session.Status != DataSyncSessionStatus.Committed)
                    {
                        warnings.Add(
                            $"An upload of {session.EntityType.ToString().ToLowerInvariant()} from {session.DateCreatedUtc:yyyy-MM-dd HH:mm} UTC was waiting for confirmation and held this customer, " +
                            "so it was deleted. Upload the file again without this customer.");
                    }
                }

                ClearSession(session);
                session.OriginalFileName = Redact(session.OriginalFileName);
            }

            var changed = new List<(DataSyncRun Run, bool IsStopped, bool HasStarted)>();
            foreach (var run in runs)
            {
                var isImport = run.Direction == DataSyncDirection.Import;
                changed.Add((
                    run,
                    isImport && (run.Status == DataSyncRunStatus.Queued || WasClearedByItsOwnCheck(run, waitingRuns ?? new HashSet<Guid>())),
                    isImport && run.Status == DataSyncRunStatus.Running && run.InputFilePath != null));
                if (isImport && run.Status == DataSyncRunStatus.Running && _mark != null)
                {
                    run.OptionsJson = DataSyncErasureMarks.Add(run.OptionsJson, [_mark]);
                }

                foreach (var path in ClearRun(run))
                {
                    files[path] = DescribeRun(run.Id);
                }

                run.OptionsJson = Redact(run.OptionsJson);
                run.SummaryJson = Redact(run.SummaryJson);
                run.InputFileName = Redact(run.InputFileName);
                run.OutputFileName = Redact(run.OutputFileName);
                run.ErrorMessage = Redact(run.ErrorMessage);
                run.StageMessage = Redact(run.StageMessage);
            }

            await db.SaveChangesAsync();
            return (changed, sessions.Select(s => DescribeUpload(s.EntityType, s.DateCreatedUtc)).ToList(), files, warnings);
        });

        Warnings.AddRange(warnings);
        _erasedHolders.UnionWith(uploads);
        foreach (var (path, description) in files)
        {
            _filesToDelete[path] = description;
        }

        foreach (var (run, isStopped, hasStarted) in runs)
        {
            if (isStopped && !_runsWithCustomer.Contains(run.Id))
            {
                AddClearedImportWarning(run);
            }

            if (hasStarted)
            {
                _runningImports.TryAdd(run.Id, run.EntityType);
            }

            _runsWithCustomer.Add(run.Id);
            _erasedHolders.Add(DescribeRun(run.Id));
            await EraseIssuesAsync(run.Id);
        }
    }

    /// <summary>
    /// The other values of a row, such as a phone number, do not say whose they are. So clear them for the whole run.
    /// </summary>
    private async Task EraseIssuesAsync(Guid runId) =>
        await WriteAsync(async db =>
        {
            foreach (var issue in await db.DataSyncIssues.Where(i => i.RunId == runId).ToListAsync())
            {
                issue.EntityKey = Redact(issue.EntityKey);
                issue.Message = Redact(issue.Message) ?? string.Empty;
                issue.RawValue = null;
                issue.SuggestedValue = null;
            }

            return await db.SaveChangesAsync();
        });

    private async Task DeleteFilesAsync()
    {
        foreach (var (path, description) in _filesToDelete)
        {
            var file = DescribeFile(path, description);
            if (artifactService == null)
            {
                RemainingFiles.Add(file);
                continue;
            }

            var isDeleted = false;
            try
            {
                isDeleted = await artifactService.TryDeleteAsync(path, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Not the exception itself: its message has the path, and that can have an address in it.
                logger.LogWarning("Failed to delete DataSync artifact {File} ({Error})", file, DataSyncArtifactService.DescribeError(ex));
            }

            if (!isDeleted)
            {
                RemainingFiles.Add(file);
                Warnings.Add($"DataSync artifact '{file}' could not be deleted. It can no longer be downloaded, and Merchello tries again every 6 hours. Check that the file is gone.");
            }
        }
    }

    private async Task RemovePendingAsync()
    {
        if (_pendingId is { } id)
        {
            await WriteAsync(db => db.DataSyncSessions.Where(s => s.Id == id).ExecuteDeleteAsync());
        }
    }

    /// <summary>
    /// The first two parts of the stored name, which are unique. The rest is the name that staff uploaded.
    /// </summary>
    private static string DescribeFile(string path, string description) =>
        DataSyncArtifactService.GetSafeReference(path) ?? $"file of {description}";

    private static string DescribeRun(Guid runId) => $"run {runId}";

    private static string DescribeUpload(DataSyncEntityType entityType, DateTime createdUtc) =>
        $"upload of {entityType.ToString().ToLowerInvariant()} from {createdUtc:yyyy-MM-dd HH:mm} UTC";

    private bool HoldsCustomer(string holder, params string?[] texts)
    {
        var matches = texts.Select(text => PersonalDataText.FindEmail(text, subject.Emails)).ToList();
        if (matches.Contains(PersonalDataMatch.Certain))
        {
            return true;
        }

        if (matches.Contains(PersonalDataMatch.Possible))
        {
            _possibleHolders.Add(holder);
        }

        return false;
    }

    private string? Redact(string? text) =>
        CustomerPrivacyService.RedactCustomerTokens(text, subject.Emails, subject.FullName, subject.OtherValues);

    private async Task<FileState> ReadFileAsync(string filePath)
    {
        try
        {
            if (!artifactService!.IsInStorageFolder(filePath))
            {
                return FileState.NotHere;
            }

            await using var stream = await artifactService.OpenReadAsync(filePath, CancellationToken.None);
            if (stream == null)
            {
                return FileState.NotHere;
            }

            var state = FileState.Clean;
            await foreach (var line in ReadLinesAsync(stream, CancellationToken.None))
            {
                switch (PersonalDataText.FindEmail(line, subject.Emails))
                {
                    case PersonalDataMatch.Certain:
                        return FileState.HoldsCustomer;
                    case PersonalDataMatch.Possible:
                        state = FileState.MayHoldCustomer;
                        break;
                }
            }

            return state;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Could not scan DataSync artifact {File} while removing a customer ({Error})",
                DescribeFile(filePath, "an import or export"), DataSyncArtifactService.DescribeError(ex));
            return FileState.Unreadable;
        }
    }

    private async Task<bool> TryAsync(Func<Task> step)
    {
        try
        {
            await step();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not remove everything about a customer from imports and exports");
            return false;
        }
    }

    private async Task<T> ReadAsync<T>(Func<MerchelloDbContext, Task<T>> read)
    {
        using var scope = scopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(read);
        scope.Complete();
        return result;
    }

    /// <summary>
    /// One short transaction. <paramref name="write"/> can run more than once, so it changes nothing but the database.
    /// </summary>
    private async Task<T> WriteAsync<T>(Func<MerchelloDbContext, Task<T>> write)
    {
        T result = default!;
        await TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                using var scope = scopeProvider.CreateScope();
                result = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    await DeadlockPriority.YieldToOthersAsync(db, CancellationToken.None);
                    return await write(db);
                });
                scope.Complete();
            },
            logger,
            "Removing a customer from imports and exports",
            CancellationToken.None);
        return result;
    }
}
