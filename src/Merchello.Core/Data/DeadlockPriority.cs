using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Data;

/// <summary>
/// Decides who loses a deadlock on SQL Server.
/// </summary>
internal static class DeadlockPriority
{
    /// <summary>
    /// If this write and another one block each other, this one is undone and the other goes on. Only for a write that is
    /// run again by <see cref="TransientDatabaseRetry"/>. SQL Server resets it when the connection is used again.
    /// </summary>
    public static async Task YieldToOthersAsync(MerchelloDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlite())
        {
            await db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW", ct);
        }
    }
}
