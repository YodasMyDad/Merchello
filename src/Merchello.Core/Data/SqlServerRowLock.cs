using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Data;

/// <summary>
/// Keeps other writers away from one row until the scope ends. A write scope on SQLite already keeps every writer out.
/// </summary>
internal static class SqlServerRowLock
{
    /// <summary>
    /// Call in a write scope before reading the row, so that what is read is still true when it is saved.
    /// </summary>
    public static async Task AcquireAsync<TEntity>(MerchelloDbContext db, Guid id, CancellationToken ct) where TEntity : class
    {
        if (db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) != true)
        {
            return;
        }

        // The name of the table comes from the model, never from a request
        var sql = $"DECLARE @locked int; SELECT @locked = 1 FROM [{db.Model.FindEntityType(typeof(TEntity))!.GetTableName()}] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {{0}}";
        await db.Database.ExecuteSqlRawAsync(sql, [id], ct);
    }
}
