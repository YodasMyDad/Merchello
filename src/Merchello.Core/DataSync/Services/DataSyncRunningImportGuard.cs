using Merchello.Core.Customers.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Keeps a customer who was removed during an import out of what the import still has to save. Counts, codes and row
/// numbers stay, so staff can look in their own file. Values do not, because a row does not say whose value it is.
/// </summary>
internal sealed class DataSyncRunningImportGuard(IDataProtectionProvider? dataProtection, DataSyncTableDocument document)
{
    public const string RemovedMessage =
        "The details were removed, because the file held a customer whose data was erased or deleted. Look at this row in your own file.";

    public const string Warning =
        "A customer in this import was erased or deleted while it ran, and the import may have created them again. " +
        "Search for customers this import created, and remove that customer again.";

    private const string StockKeyPrefix = "stock:";

    private readonly Dictionary<string, PersonalDataMatch> _checkedMarks = [];
    private HashSet<string>? _emails;
    private HashSet<string>? _possibleEmails;

    /// <summary>
    /// The marks of removals that are not finished. Such a removal may not have marked this run yet, and does not when the
    /// run ends first. Read them before the run: a removal first marks the runs, and then removes its pending row. Also
    /// read them before the run is locked, because a removal locks sessions first and runs after that.
    /// </summary>
    public Task<List<string>> ReadPendingMarksAsync(MerchelloDbContext db, CancellationToken ct) =>
        DataSyncPendingErasures.ReadMarksAsync(db, dataProtection, ct);

    /// <summary>
    /// Whether one of the marks in the run's options is for a customer in the file, or in the records and issues. Only
    /// when that is possible but not certain, the values stay.
    /// </summary>
    public PersonalDataMatch FindRemovedCustomer(
        string? runOptions,
        IReadOnlyCollection<string> pendingMarks,
        IEnumerable<DataSyncRunRecord> records,
        IEnumerable<DataSyncIssue> issues)
    {
        List<string> marks = [.. DataSyncErasureMarks.Read(runOptions).Union(pendingMarks)];
        if (marks.Count == 0)
        {
            return PersonalDataMatch.None;
        }

        if (_emails == null)
        {
            (_emails, _possibleEmails) = FindEmails(document.Headers.Concat(document.Rows.SelectMany(r => r.Values.Values)));
        }

        foreach (var mark in marks.Where(m => !_checkedMarks.ContainsKey(m)))
        {
            _checkedMarks[mark] = Match([mark], _emails, _possibleEmails!);
        }

        // An import can also find a customer by something else than the address, and report the stored one.
        var (stored, possiblyStored) = FindEmails(records.Select(r => r.ExternalKey)
            .Concat(issues.SelectMany(i => new[] { i.EntityKey, i.Message, i.RawValue, i.SuggestedValue })));
        return marks.Select(m => _checkedMarks[m]).Append(Match(marks, stored, possiblyStored)).Max();
    }

    private PersonalDataMatch Match(List<string> marks, HashSet<string> emails, HashSet<string> possibleEmails)
    {
        if (emails.Count + possibleEmails.Count == 0)
        {
            return PersonalDataMatch.None;
        }

        // A mark that cannot be read counts as certain: only the values in a report are lost.
        return DataSyncErasureMarks.Matches(dataProtection, marks, emails) != false
            ? PersonalDataMatch.Certain
            : DataSyncErasureMarks.Matches(dataProtection, marks, possibleEmails) == true
                ? PersonalDataMatch.Possible
                : PersonalDataMatch.None;
    }

    private static (HashSet<string> Certain, HashSet<string> Possible) FindEmails(IEnumerable<string?> texts)
    {
        var matches = texts.SelectMany(PersonalDataText.FindEmailMatches).ToLookup(m => m.Match, m => m.Email);
        return ([.. matches[PersonalDataMatch.Certain]], [.. matches[PersonalDataMatch.Possible]]);
    }

    /// <summary>
    /// The same for the records and issues that are saved already. Records and issues each in their own transaction.
    /// </summary>
    [CrossStoreQuery("Clears the records and issues of one run.")]
    public static async Task RemoveStoredValuesAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        Guid runId,
        CancellationToken ct)
    {
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(db => RemoveStoredKeysAsync(db, runId, ct));
            scope.Complete();
        }

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(db => db.DataSyncIssues
                .Where(i => i.RunId == runId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.EntityKey, (string?)null)
                    .SetProperty(i => i.Message, RemovedMessage)
                    .SetProperty(i => i.RawValue, (string?)null)
                    .SetProperty(i => i.SuggestedValue, (string?)null), ct));
            scope.Complete();
        }
    }

    public static Task<int> RemoveStoredKeysAsync(MerchelloDbContext db, Guid runId, CancellationToken ct) =>
        db.DataSyncRunRecords
            .Where(r => r.RunId == runId && r.ExternalKey != null && !r.ExternalKey.StartsWith(StockKeyPrefix))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExternalKey, (string?)null), ct);

    public static void RemoveValues(DataSyncRunRecord record)
    {
        // A revert needs the key of a stock record. It holds IDs and numbers.
        if (record.ExternalKey?.StartsWith(StockKeyPrefix, StringComparison.Ordinal) != true)
        {
            record.ExternalKey = null;
        }
    }

    public static void RemoveValues(DataSyncIssue issue)
    {
        issue.EntityKey = null;
        issue.Message = RemovedMessage;
        issue.RawValue = null;
        issue.SuggestedValue = null;
    }
}
