using System.Globalization;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.ProductSync.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Lets one import run at a time, on all servers together. The imports of DataSync and of the older product sync count as
/// one kind, because both change products. A revert of an import does so too, so it never runs beside an import either.
/// </summary>
internal static class SyncImportClaim
{
    /// <summary>
    /// Minutes without a sign of life (<see cref="DataSyncRun.RevertedAtUtc"/>) after which a revert counts as abandoned.
    /// </summary>
    public const int RevertTimeoutMinutes = 10;

    /// <summary>
    /// Two servers must not each start another import: neither sees the other's uncommitted claim. On SQLite the write scope
    /// already lets only one in. Take the lock before the first read, or two servers that each read the queue would wait for
    /// each other's rows.
    /// </summary>
    public static async Task LockAsync(MerchelloDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlite())
        {
            await db.Database.ExecuteSqlRawAsync(
                "EXEC sp_getapplock @Resource = 'merchello:datasync-claim', @LockMode = 'Exclusive', @LockOwner = 'Transaction'", ct);
        }
    }

    /// <summary>
    /// The running import, in words for staff, or null. Only certain after <see cref="LockAsync"/>, in the same transaction.
    /// </summary>
    [CrossStoreQuery("An import of any store keeps the next one waiting.")]
    public static async Task<string?> FindRunningImportAsync(MerchelloDbContext db, CancellationToken ct)
    {
        if (await db.DataSyncRuns.AnyAsync(r => r.Direction == DataSyncDirection.Import && r.Status == DataSyncRunStatus.Running, ct))
        {
            return "another import";
        }

        // Staff see these runs nowhere else, so say what it is and since when
        var productSync = await db.ProductSyncRuns
            .Where(r => r.Direction == ProductSyncDirection.Import && r.Status == ProductSyncRunStatus.Running)
            .Select(r => new { StartedAtUtc = r.StartedAtUtc ?? r.DateCreatedUtc })
            .FirstOrDefaultAsync(ct);
        return productSync == null
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"the product sync import that started at {productSync.StartedAtUtc:yyyy-MM-dd HH:mm} UTC");
    }

    /// <summary>
    /// What an import has to wait for, in words for staff, or null. Only certain after <see cref="LockAsync"/>, in the same
    /// transaction.
    /// </summary>
    [CrossStoreQuery("A revert in any store keeps the next import waiting.")]
    public static async Task<string?> FindImportBlockerAsync(MerchelloDbContext db, CancellationToken ct)
    {
        var import = await FindRunningImportAsync(db, ct);
        if (import != null)
        {
            return import;
        }

        return await db.DataSyncRuns.AnyAsync(
            r => r.Status != DataSyncRunStatus.Reverted && r.RevertedAtUtc >= DateTime.UtcNow.AddMinutes(-RevertTimeoutMinutes), ct)
            ? "the revert of an earlier import"
            : null;
    }
}
