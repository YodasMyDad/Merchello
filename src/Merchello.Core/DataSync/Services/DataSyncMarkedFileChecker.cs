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
/// Checks files that <see cref="DataSyncErasureMarks"/> are set for, on the server that has them. A file that holds a
/// removed customer is deleted, with everything that was stored from it. Otherwise the mark goes and nothing changes.
/// </summary>
internal sealed class DataSyncMarkedFileChecker(
    IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
    IDataSyncArtifactService artifactService,
    IDataProtectionProvider? dataProtection,
    ILogger logger)
{
    /// <summary>
    /// For staff, on a run that they can look at.
    /// </summary>
    public const string PossibleMessage =
        "This may hold a customer whose data was erased or deleted, but the address in it can also be read as someone else's, so nothing was changed. Please check it yourself.";

    public const string NotDownloadableMessage =
        "A file of this run cannot be downloaded now, because this server could not check it for customers whose data was erased or deleted. " +
        "Try again later. If this stays, check that all servers share their data protection keys.";

    private const int MaxPendingReads = 5;

    private sealed record MarkedRow(Guid Id, bool IsSession, bool HasEnded, string? Json, List<string> Paths);

    public async Task<DataSyncFileCheck> CheckSessionAsync(DataSyncSession session, CancellationToken ct) =>
        await CheckAsync(ToRow(session), ct);

    /// <summary>
    /// Also finds a customer whose removal is not finished, so nothing is missed between that and the marks.
    /// </summary>
    [CrossStoreQuery("Checks the files of one run that the caller has already loaded.")]
    public async Task<DataSyncFileCheck> CheckRunAsync(Guid runId, CancellationToken ct)
    {
        // In this order: a removal first marks the runs, and then removes its pending row.
        var pendingMarks = await ReadPendingMarksAsync(ct);
        if (pendingMarks.Count > 0)
        {
            using var writeScope = scopeProvider.CreateScope();
            await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                // Stored, so that an import that goes on still knows them when it saves its result.
                var (_, runs) = await DataSyncCustomerDataEraser.LockAsync(db, [], [runId], ct);
                foreach (var locked in runs)
                {
                    locked.OptionsJson = DataSyncErasureMarks.Add(locked.OptionsJson, pendingMarks);
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            writeScope.Complete();
        }

        DataSyncRun? run;
        using (var readScope = scopeProvider.CreateScope())
        {
            run = await readScope.ExecuteWithContextAsync(db => db.DataSyncRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct));
            readScope.Complete();
        }

        return run == null ? DataSyncFileCheck.Unknown : await CheckAsync(ToRow(run), ct);
    }

    /// <summary>
    /// Tells staff on the run's card why a download did not work.
    /// </summary>
    [CrossStoreQuery("Changes the message of one run that the caller has already loaded.")]
    public async Task AddNotDownloadableNoteAsync(Guid runId, CancellationToken ct) =>
        await ChangeEndedRunAsync(runId, run => run.StageMessage = AddNote(run.StageMessage, NotDownloadableMessage), ct);

    /// <summary>
    /// Checks every marked file that this server has.
    /// </summary>
    [CrossStoreQuery("Checks the files of every store for customers who were removed. Nothing reaches the caller.")]
    public async Task CheckAllAsync(CancellationToken ct)
    {
        List<MarkedRow> rows;
        using (var scope = scopeProvider.CreateScope())
        {
            rows = await scope.ExecuteWithContextAsync(async db =>
            {
                var sessions = await db.DataSyncSessions.AsNoTracking()
                    .Where(s => s.TransformsJson!.Contains(DataSyncErasureMarks.Marker) &&
                                s.SourceAdapterAlias != DataSyncPendingErasures.Alias)
                    .ToListAsync(ct);
                var runs = await db.DataSyncRuns.AsNoTracking()
                    .Where(r => r.OptionsJson!.Contains(DataSyncErasureMarks.Marker) &&
                                r.Status != DataSyncRunStatus.Running)
                    .ToListAsync(ct);
                return (List<MarkedRow>)[.. sessions.Select(ToRow), .. runs.Select(ToRow)];
            });
            scope.Complete();
        }

        foreach (var row in rows)
        {
            await CheckAsync(row, ct);
        }
    }

    /// <summary>
    /// Waits for a removal that is being saved right now. An import that could not ask must not start.
    /// </summary>
    private async Task<List<string>> ReadPendingMarksAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await DataSyncPendingErasures.ReadMarksAsync(scopeProvider, dataProtection, ct);
            }
            catch (Exception ex) when (attempt < MaxPendingReads && ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not look for customers who are being removed. Trying again.");
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
            }
        }
    }

    private async Task<DataSyncFileCheck> CheckAsync(MarkedRow row, CancellationToken ct)
    {
        var marks = DataSyncErasureMarks.Read(row.Json);
        if (marks.Count == 0)
        {
            return DataSyncFileCheck.Clean;
        }

        HashSet<string> certain = [];
        HashSet<string> possible = [];
        foreach (var path in row.Paths)
        {
            if (!await TryReadEmailsAsync(path, certain, possible, ct))
            {
                return DataSyncFileCheck.Unknown;
            }
        }

        if (!row.IsSession)
        {
            // An import that ran during the erasure can have saved the customer after that.
            foreach (var text in await ReadStoredTextsAsync(row.Id, ct))
            {
                AddEmails(text, certain, possible);
            }
        }

        switch (DataSyncErasureMarks.Matches(dataProtection, marks, certain))
        {
            case true:
                await ClearAsync(row, ct);
                return DataSyncFileCheck.Deleted;
            case null:
                logger.LogWarning(
                    "DataSync could not check whether the files of {Kind} {Id} hold a customer who was erased. Do the servers share their data protection keys?",
                    row.IsSession ? "session" : "run", row.Id);
                return DataSyncFileCheck.Unknown;
        }

        if (DataSyncErasureMarks.Matches(dataProtection, marks, possible) != true)
        {
            await RemoveMarksAsync(row, isPossible: false, ct);
            return DataSyncFileCheck.Clean;
        }

        // An import that still has to run, or runs, needs the mark: it tells staff at the end.
        if (row.HasEnded)
        {
            await RemoveMarksAsync(row, isPossible: true, ct);
        }

        return DataSyncFileCheck.Possible;
    }

    private static void AddEmails(string? text, HashSet<string> certain, HashSet<string> possible)
    {
        foreach (var (email, match) in PersonalDataText.FindEmailMatches(text))
        {
            (match == PersonalDataMatch.Certain ? certain : possible).Add(email);
        }
    }

    private async Task<bool> TryReadEmailsAsync(string path, HashSet<string> certain, HashSet<string> possible, CancellationToken ct)
    {
        try
        {
            if (!artifactService.IsInStorageFolder(path))
            {
                return false;
            }

            await using var stream = await artifactService.OpenReadAsync(path, ct);
            if (stream == null)
            {
                return false;
            }

            await foreach (var line in DataSyncCustomerDataEraser.ReadLinesAsync(stream, ct))
            {
                AddEmails(line, certain, possible);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                "Could not check DataSync file {File} for customers who were erased ({Error})",
                DataSyncArtifactService.GetSafeReference(path) ?? "with an unknown name", DataSyncArtifactService.DescribeError(ex));
            return false;
        }
    }

    private async Task<List<string?>> ReadStoredTextsAsync(Guid runId, CancellationToken ct)
    {
        using var scope = scopeProvider.CreateScope();
        var texts = await scope.ExecuteWithContextAsync(async db =>
        {
            var keys = await db.DataSyncRunRecords
                .Where(r => r.RunId == runId && r.ExternalKey != null)
                .Select(r => r.ExternalKey)
                .ToListAsync(ct);
            var issues = await db.DataSyncIssues
                .Where(i => i.RunId == runId)
                .Select(i => new { i.EntityKey, i.Message, i.RawValue, i.SuggestedValue })
                .ToListAsync(ct);
            return keys.Concat(issues.SelectMany(i => new[] { i.EntityKey, i.Message, i.RawValue, i.SuggestedValue })).ToList();
        });
        scope.Complete();
        return texts;
    }

    private async Task RemoveMarksAsync(MarkedRow row, bool isPossible, CancellationToken ct)
    {
        // Only while nothing changed: another customer may have been erased since the file was read.
        var json = DataSyncErasureMarks.Remove(row.Json);
        bool isRemoved;
        using (var scope = scopeProvider.CreateScope())
        {
            isRemoved = await scope.ExecuteWriteWithContextAsync(async db => (row.IsSession
                ? await db.DataSyncSessions.Where(s => s.Id == row.Id && s.TransformsJson == row.Json)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.TransformsJson, json), ct)
                : await db.DataSyncRuns.Where(r => r.Id == row.Id && r.OptionsJson == row.Json)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.OptionsJson, json), ct)) == 1);
            scope.Complete();
        }

        if (isRemoved && !row.IsSession && row.HasEnded)
        {
            await ChangeEndedRunAsync(
                row.Id,
                run =>
                {
                    var message = RemoveNote(run.StageMessage, NotDownloadableMessage);
                    run.StageMessage = isPossible ? AddNote(message, PossibleMessage) : message;
                },
                ct);
        }
    }

    [CrossStoreQuery("Changes the message of one run that the caller has already loaded.")]
    private async Task ChangeEndedRunAsync(Guid runId, Action<DataSyncRun> change, CancellationToken ct)
    {
        using var scope = scopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var (_, runs) = await DataSyncCustomerDataEraser.LockAsync(db, [], [runId], ct);
            if (runs is [var run] && DataSyncStoredDataCleaner.HasEnded(run.Status))
            {
                change(run);
                await db.SaveChangesAsync(ct);
            }

            return true;
        });
        scope.Complete();
    }

    internal static string AddNote(string? message, string note)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return note;
        }

        return message.Contains(note, StringComparison.Ordinal)
            ? message
            : $"{DataSyncHelpers.Truncate(message, DataSyncService.StageMessageMaxLength - note.Length - 1)} {note}";
    }

    private static string? RemoveNote(string? message, string note) =>
        message?.Replace(note, string.Empty, StringComparison.Ordinal).Trim() is { Length: > 0 } rest ? rest : null;

    [CrossStoreQuery("A session and its run share a file. Both lose it.")]
    private async Task ClearAsync(MarkedRow row, CancellationToken ct)
    {
        List<Guid> sessionIds;
        List<Guid> runIds;
        using (var scope = scopeProvider.CreateScope())
        {
            (sessionIds, runIds) = await scope.ExecuteWithContextAsync(async db => (
                await db.DataSyncSessions
                    .Where(s => (row.IsSession && s.Id == row.Id) ||
                                (s.ArtifactFilePath != null && row.Paths.Contains(s.ArtifactFilePath)))
                    .Select(s => s.Id)
                    .ToListAsync(ct),
                await db.DataSyncRuns
                    .Where(r => (!row.IsSession && r.Id == row.Id) ||
                                (r.InputFilePath != null && row.Paths.Contains(r.InputFilePath)))
                    .Select(r => r.Id)
                    .ToListAsync(ct)));
            scope.Complete();
        }

        // Records and issues first, in their own transactions: a batch of an import locks its records before its run. If
        // this stops halfway, the mark is still there.
        foreach (var runId in runIds)
        {
            await DataSyncRunningImportGuard.RemoveStoredValuesAsync(scopeProvider, runId, ct);
        }

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var (sessions, runs) = await DataSyncCustomerDataEraser.LockAsync(db, sessionIds, runIds, ct);
                sessions.ForEach(DataSyncCustomerDataEraser.ClearSession);
                runs.ForEach(run => DataSyncCustomerDataEraser.ClearRun(run));
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        logger.LogWarning(
            "Deleted the files of DataSync {Kind} {Id}, because they held a customer whose data was erased or deleted. An import that still has to run needs a new upload without that customer.",
            row.IsSession ? "session" : "run", row.Id);
        foreach (var path in row.Paths)
        {
            await artifactService.DeleteIfExistsAsync(path, CancellationToken.None);
        }
    }

    private static MarkedRow ToRow(DataSyncSession session) =>
        new(session.Id, IsSession: true, HasEnded: false, session.TransformsJson, GetPaths(session));

    private static MarkedRow ToRow(DataSyncRun run) =>
        new(run.Id, IsSession: false, DataSyncStoredDataCleaner.HasEnded(run.Status), run.OptionsJson, GetPaths(run));

    private static List<string> GetPaths(DataSyncSession session) =>
        string.IsNullOrWhiteSpace(session.ArtifactFilePath) ? [] : [session.ArtifactFilePath];

    private static List<string> GetPaths(DataSyncRun run) =>
        [.. new[] { run.InputFilePath, run.OutputFilePath, run.ErrorReportFilePath, run.RedirectMapFilePath }
            .OfType<string>()
            .Where(p => !string.IsNullOrWhiteSpace(p))];
}
