using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Data.Extensions;

/// <summary>
/// Write-scope extension methods on <see cref="IEfCoreScope{TDbContext}"/> and <see cref="MerchelloDbContext"/>
/// that promote Umbraco's SQLite <c>BEGIN DEFERRED</c> transactions to a <c>RESERVED</c> write lock before the
/// first <c>SELECT</c>, preventing 30-second <c>SQLITE_BUSY_SNAPSHOT</c> timeouts under WAL concurrency while
/// keeping pure read scopes 100% concurrent and adding zero SQL/locking overhead on SQL Server.
/// </summary>
public static class MerchelloEfCoreScopeExtensions
{
    private static readonly string PromoteWriteLockSql =
        $"UPDATE umbracoLock SET value = (CASE WHEN value = 1 THEN -1 ELSE 1 END) WHERE id = {MerchelloSqliteLocks.WriteLockId};";

    private static readonly string SeedWriteLockSql =
        $"INSERT OR IGNORE INTO umbracoLock (id, value, name) VALUES ({MerchelloSqliteLocks.WriteLockId}, 1, '{MerchelloSqliteLocks.WriteLockName}');";

    private static readonly object PromotedSentinel = new();
    private static readonly object MissingTableSentinel = new();

    private static readonly ConditionalWeakTable<DbTransaction, object> PromotedTransactions = new();
    private static readonly ConditionalWeakTable<DbConnection, object> MissingLockTableConnections = new();
    private static readonly ConcurrentDictionary<string, byte> MissingLockTableDataSources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Executes a write operation inside <paramref name="scope"/>, promoting SQLite deferred transactions
    /// to a <c>RESERVED</c> write lock before the callback's first query executes.
    /// Delegates to <see cref="IEfCoreScope{TDbContext}.ExecuteWithContextAsync{T}(Func{TDbContext, Task{T}})"/>
    /// so existing <c>Moq</c> unit tests remain compatible and SQL Server incurs zero extra SQL.
    /// </summary>
    public static Task<T> ExecuteWriteWithContextAsync<T>(
        this IEfCoreScope<MerchelloDbContext> scope,
        Func<MerchelloDbContext, Task<T>> method,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(method);

        return scope.ExecuteWithContextAsync(async db =>
        {
            await db.EnsureSqliteWriteLockAsync(cancellationToken);
            return await method(db);
        });
    }

    /// <summary>
    /// Executes a void write operation inside <paramref name="scope"/>, promoting SQLite deferred transactions
    /// to a <c>RESERVED</c> write lock before the callback's first query executes.
    /// </summary>
    public static Task ExecuteWriteWithContextAsync(
        this IEfCoreScope<MerchelloDbContext> scope,
        Func<MerchelloDbContext, Task> method,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(method);

        return scope.ExecuteWithContextAsync(async db =>
        {
            await db.EnsureSqliteWriteLockAsync(cancellationToken);
            await method(db);
            return true;
        });
    }

    /// <summary>
    /// Promotes the active SQLite deferred transaction on <paramref name="db"/> to a <c>RESERVED</c> write lock
    /// by updating Umbraco's <c>umbracoLock</c> row <see cref="MerchelloSqliteLocks.WriteLockId"/>.
    /// Must be called BEFORE the first <c>SELECT</c> in the scope to avoid <c>SQLITE_BUSY_SNAPSHOT</c>.
    /// No-ops immediately on SQL Server, when no transaction is active, when the transaction was already promoted
    /// (re-entrant nested scopes), or in isolated SQLite unit-test databases that do not contain <c>umbracoLock</c>.
    /// </summary>
    public static async Task EnsureSqliteWriteLockAsync(
        this MerchelloDbContext db,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (!db.Database.IsSqlite())
        {
            return;
        }

        var dbTransaction = db.Database.CurrentTransaction?.GetDbTransaction();
        if (dbTransaction is null)
        {
            return;
        }

        if (PromotedTransactions.TryGetValue(dbTransaction, out _))
        {
            return;
        }

        var connection = db.Database.GetDbConnection();
        if (MissingLockTableConnections.TryGetValue(connection, out _))
        {
            return;
        }

        var dataSource = connection.DataSource;
        var isFileBacked = !IsInMemoryOrSharedMemoryDataSource(dataSource, connection.ConnectionString);
        if (isFileBacked && MissingLockTableDataSources.ContainsKey(dataSource))
        {
            return;
        }

        try
        {
            // Execute the UPDATE directly as statement #1 (never run a SELECT first, which would pin a WAL read snapshot).
            var rowsAffected = await db.Database.ExecuteSqlRawAsync(PromoteWriteLockSql, cancellationToken);
            if (rowsAffected == 0)
            {
                // Self-heal freshly restored databases where the Merchello lock row has not yet been seeded.
                await db.Database.ExecuteSqlRawAsync(SeedWriteLockSql, cancellationToken);
                await db.Database.ExecuteSqlRawAsync(PromoteWriteLockSql, cancellationToken);
            }

            PromotedTransactions.AddOrUpdate(dbTransaction, PromotedSentinel);
        }
        catch (Exception ex) when (IsMissingUmbracoLockTableException(ex))
        {
            // Isolated SQLite unit-test databases have only Merchello tables and no Umbraco umbracoLock table.
            // Never cache false on transient errors (busy/locked/IO) — only when SQLite explicitly reports no such table.
            MissingLockTableConnections.AddOrUpdate(connection, MissingTableSentinel);
            if (isFileBacked && !string.IsNullOrWhiteSpace(dataSource))
            {
                MissingLockTableDataSources[dataSource] = 0;
            }
        }
    }

    /// <summary>
    /// Clears any cached missing-<c>umbracoLock</c> entry for <paramref name="dataSource"/> after startup seeding.
    /// </summary>
    public static void NotifyUmbracoLockSeeded(string? dataSource)
    {
        if (!string.IsNullOrWhiteSpace(dataSource))
        {
            MissingLockTableDataSources.TryRemove(dataSource, out _);
        }
    }

    private static bool IsInMemoryOrSharedMemoryDataSource(string? dataSource, string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(dataSource) ||
            dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(connectionString) &&
               connectionString.Contains("mode=memory", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingUmbracoLockTableException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqliteException &&
                sqliteException.SqliteErrorCode == 1 &&
                sqliteException.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) &&
                sqliteException.Message.Contains("umbracoLock", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
