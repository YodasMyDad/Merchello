using System.Linq.Expressions;
using Merchello.Core.Data;
using Merchello.Core.Settings.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Settings.Services;

internal static class StoreRowLock
{
    /// <summary>
    /// Makes other saves of the same stores wait until this transaction ends, so the values that are read next stay
    /// current. SQLite needs nothing: a write scope already has the only write lock.
    /// </summary>
    /// <remarks>
    /// Take it before the first write to the store or to a table that refers to stores. SQL Server also reads the store row
    /// to check such a reference, so a save that writes first and one that locks first would block each other. Lock
    /// several stores in one call, with a condition that is true for all, so that everybody locks them in the same order.
    /// </remarks>
    public static async Task LockAsync(
        MerchelloDbContext db,
        Expression<Func<MerchelloStore, bool>> stores,
        CancellationToken ct)
    {
        if (db.Database.IsSqlServer())
        {
            await db.MerchelloStores
                .Where(stores)
                .ExecuteUpdateAsync(x => x.SetProperty(store => store.DateUpdatedUtc, store => store.DateUpdatedUtc), ct);
        }
    }
}
