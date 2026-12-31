using Merchello.Core.Data;
using Merchello.Core.Markets.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Markets.Services;

/// <summary>
/// A store has at most one default market. Checkout uses it for countries that no market lists, so a second one makes the
/// price depend on the order of the rows. Older versions could leave two; the next save or import repairs that.
/// </summary>
internal static class DefaultMarketRule
{
    /// <summary>
    /// Makes other servers wait until this transaction ends. Without it, two of them each add a default without seeing the
    /// one of the other. On SQLite the write scope already lets only one in. Take it before the first query.
    /// </summary>
    public static async Task LockAsync(MerchelloDbContext db, CancellationToken ct)
    {
        if (db.Database.IsSqlite())
        {
            return;
        }

        // 25 seconds, because the default time limit of a command is 30 and its error says nothing useful.
        await db.Database.ExecuteSqlRawAsync(
            """
            DECLARE @result int;
            EXEC @result = sp_getapplock @Resource = 'merchello:markets', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 25000;
            IF @result < 0 THROW 51000, 'Another change to the markets did not finish in time. Try again.', 1;
            """,
            ct);
    }

    /// <summary>The markets of a store. Markets without a store belong to the default store.</summary>
    public static async Task<IQueryable<Market>> InStoreAsync(MerchelloDbContext db, Guid? storeId, CancellationToken ct)
    {
        var defaultStoreId = await db.MerchelloStores
            .Where(s => s.IsDefault)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefaultAsync(ct);
        return storeId == null || storeId == defaultStoreId
            ? db.Markets.Where(m => m.StoreId == null || m.StoreId == defaultStoreId)
            : db.Markets.Where(m => m.StoreId == storeId);
    }

    /// <summary>
    /// The default markets, starting with the one that checkout uses now. The database sorts, as it does for
    /// <see cref="MarketService.GetMarketsAsync"/>, so both pick the same one. Inactive markets come last: checkout skips them.
    /// </summary>
    public static IQueryable<Market> DefaultsInCheckoutOrder(IQueryable<Market> markets) => markets
        .Where(m => m.IsDefault)
        .OrderByDescending(m => m.IsActive)
        .ThenBy(m => m.SortOrder)
        .ThenBy(m => m.Name)
        .ThenBy(m => m.Id);

    /// <summary>
    /// Leaves one default in the store and returns its ID. That is <paramref name="newDefaultId"/> when given, otherwise the
    /// one that checkout uses now, so that prices do not change. <paramref name="noDefaultId"/> is never kept.
    /// </summary>
    public static async Task<Guid?> KeepOneAsync(
        MerchelloDbContext db,
        Guid? storeId,
        Guid? newDefaultId,
        Guid? noDefaultId,
        CancellationToken ct)
    {
        var defaults = await DefaultsInCheckoutOrder(await InStoreAsync(db, storeId, ct)).ToListAsync(ct);
        var keptId = newDefaultId ?? defaults.FirstOrDefault(m => m.Id != noDefaultId)?.Id;
        foreach (var market in defaults.Where(m => m.Id != keptId))
        {
            market.IsDefault = false;
            market.DateUpdatedUtc = DateTime.UtcNow;
        }

        return keptId;
    }
}
