using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Clears values copied from customers' files out of presets, finished sessions and runs. Older versions stored them
/// there for good. A row is changed only while it still holds such a value, so running this again does nothing.
/// What an import that has not finished may still need is left alone. The next clean-up after it ends removes it.
/// </summary>
internal static class DataSyncStoredDataCleaner
{
    /// <returns>The number of rows that were changed.</returns>
    [CrossStoreQuery("Clears stored personal data for every store. Only a count reaches the caller.")]
    public static async Task<int> CleanAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        CancellationToken ct)
    {
        List<Guid> presetIds;
        List<Guid> sessionIds;
        List<Guid> runIds;
        using (var scope = scopeProvider.CreateScope())
        {
            (presetIds, sessionIds, runIds) = await scope.ExecuteWithContextAsync(async db => (
                await db.DataSyncMappingPresets
                    .Where(p => p.ColumnMappingsJson.Contains(DataSyncStoredMappings.SampleValueMarker))
                    .Select(p => p.Id)
                    .ToListAsync(ct),
                await db.DataSyncSessions
                    .Where(s => s.Status == DataSyncSessionStatus.Committed &&
                                !db.DataSyncRuns.Any(r => r.SessionId == s.Id &&
                                                          (r.Status == DataSyncRunStatus.Queued || r.Status == DataSyncRunStatus.Running)) &&
                                (s.ColumnMappingsJson!.Contains(DataSyncStoredMappings.SampleValueMarker) ||
                                 s.CellOverridesJson != null ||
                                 s.LastValidationJson != null ||
                                 s.DryRunPreviewJson != null))
                    .Select(s => s.Id)
                    .ToListAsync(ct),
                await db.DataSyncRuns
                    .Where(r => r.Status != DataSyncRunStatus.Queued &&
                                r.Status != DataSyncRunStatus.Running &&
                                (r.OptionsJson!.Contains(DataSyncStoredMappings.SampleValueMarker) ||
                                 r.OptionsJson!.Contains(DataSyncStoredMappings.CellOverrideMarker)))
                    .Select(r => r.Id)
                    .ToListAsync(ct)));
            scope.Complete();
        }

        // One short write per row: a preset or run saved by someone else in the meantime is read again here.
        var changed = 0;
        foreach (var id in presetIds)
        {
            changed += await WriteAsync(scopeProvider, async db =>
            {
                var stored = await db.DataSyncMappingPresets
                    .Where(p => p.Id == id)
                    .Select(p => p.ColumnMappingsJson)
                    .FirstOrDefaultAsync(ct);
                var stripped = DataSyncStoredMappings.StripMappings(stored) ?? "[]";

                // Never write over mappings that staff saved a moment ago.
                return await db.DataSyncMappingPresets
                    .Where(p => p.Id == id && p.ColumnMappingsJson == stored)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.ColumnMappingsJson, stripped), ct);
            });
        }

        foreach (var id in sessionIds)
        {
            changed += await WriteAsync(scopeProvider, async db =>
            {
                var session = await db.DataSyncSessions.FirstOrDefaultAsync(s => s.Id == id, ct);
                if (session != null)
                {
                    ClearCommittedSession(session);
                }

                return await db.SaveChangesAsync(ct);
            });
        }

        foreach (var id in runIds)
        {
            changed += await WriteAsync(scopeProvider, async db =>
            {
                var run = await db.DataSyncRuns.FirstOrDefaultAsync(r => r.Id == id, ct);
                if (run != null)
                {
                    run.OptionsJson = DataSyncStoredMappings.StripRunOptions(run.OptionsJson);
                }

                return await db.SaveChangesAsync(ct);
            });
        }

        return changed;
    }

    /// <summary>
    /// The run holds everything the import needs, so a committed session keeps no values from the file.
    /// </summary>
    public static void ClearCommittedSession(DataSyncSession session)
    {
        session.ColumnMappingsJson = DataSyncStoredMappings.StripMappings(session.ColumnMappingsJson);
        session.CellOverridesJson = null;
        session.LastValidationJson = null;
        session.DryRunPreviewJson = null;
    }

    public static bool HasEnded(DataSyncRunStatus status) =>
        status is not (DataSyncRunStatus.Queued or DataSyncRunStatus.Running);

    private static async Task<int> WriteAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        Func<MerchelloDbContext, Task<int>> write)
    {
        using var scope = scopeProvider.CreateScope();
        var changed = await scope.ExecuteWriteWithContextAsync(write);
        scope.Complete();
        return changed > 0 ? 1 : 0;
    }
}
