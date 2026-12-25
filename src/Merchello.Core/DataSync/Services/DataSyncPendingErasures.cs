using System.Security.Cryptography;
using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Customers who were removed, but whose data in imports and exports is still being removed. That happens after the
/// removal itself is saved, because the two together would block a running import.
/// </summary>
/// <remarks>
/// <para>
/// Each one is a row in the sessions table, saved together with the removal. It is there for the seconds that the rest
/// takes. An import that starts in those seconds checks its file against it. If the server stops halfway, the clean-up
/// finishes the work with it.
/// </para>
/// <para>
/// It holds the customer's address, because the clean-up needs it, encrypted with the site's data protection keys. A row
/// that nobody can read goes when old runs go.
/// </para>
/// </remarks>
internal static class DataSyncPendingErasures
{
    /// <summary>
    /// In <see cref="DataSyncSession.SourceAdapterAlias"/>. No import has it.
    /// </summary>
    public const string Alias = "merchello-pending-erasure";

    /// <summary>
    /// Longer than the work after a removal normally takes.
    /// </summary>
    public static readonly TimeSpan MaxNormalDuration = TimeSpan.FromMinutes(10);

    private const string Purpose = "Merchello.DataSync.PendingErasure.v1";

    /// <summary>
    /// Null when this site has no data protection. The rest is then done once, and not repeated after a failure.
    /// </summary>
    public static DataSyncSession? Create(IDataProtectionProvider? dataProtection, DataSyncErasureSubject subject, string? mark)
    {
        if (dataProtection == null)
        {
            return null;
        }

        var content = JsonSerializer.SerializeToUtf8Bytes(subject);
        return new DataSyncSessionFactory().CreatePendingErasure(
            Alias,
            Convert.ToBase64String(dataProtection.CreateProtector(Purpose).Protect(content)),
            mark == null ? null : DataSyncErasureMarks.Add(null, [mark]));
    }

    public static DataSyncErasureSubject? ReadSubject(IDataProtectionProvider? dataProtection, DataSyncSession pending)
    {
        try
        {
            return dataProtection == null
                ? null
                : JsonSerializer.Deserialize<DataSyncErasureSubject>(
                    dataProtection.CreateProtector(Purpose).Unprotect(Convert.FromBase64String(pending.OptionsJson ?? string.Empty)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null; // Another server wrote it, with other keys.
        }
    }

    /// <summary>
    /// The marks of all of them. Waits for a removal that is being saved right now.
    /// </summary>
    public static async Task<List<string>> ReadMarksAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        IDataProtectionProvider? dataProtection,
        CancellationToken ct)
    {
        using var scope = scopeProvider.CreateScope();
        var marks = await scope.ExecuteWithContextAsync(db => ReadMarksAsync(db, dataProtection, ct));
        scope.Complete();
        return marks;
    }

    /// <summary>
    /// The same inside a transaction. A mark that this server cannot read counts only while its removal can still be
    /// going on. After that it would stop every download, and warn about every import, for as long as its row stays.
    /// </summary>
    [CrossStoreQuery("A customer has no store, so every import checks for every customer who was removed.")]
    public static async Task<List<string>> ReadMarksAsync(
        MerchelloDbContext db,
        IDataProtectionProvider? dataProtection,
        CancellationToken ct)
    {
        var rows = await db.DataSyncSessions
            .Where(s => s.SourceAdapterAlias == Alias)
            .Select(s => new { s.TransformsJson, s.DateCreatedUtc })
            .ToListAsync(ct);
        var oldest = DateTime.UtcNow - MaxNormalDuration;
        return
        [
            .. rows.SelectMany(row => DataSyncErasureMarks.Read(row.TransformsJson)
                .Where(mark => row.DateCreatedUtc >= oldest || DataSyncErasureMarks.IsReadable(dataProtection, mark)))
        ];
    }
}
