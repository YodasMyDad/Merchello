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
