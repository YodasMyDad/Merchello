using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Shared.Services;
using Merchello.Core.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Persistence.Sqlite.Services;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// Real file-backed WAL SQLite concurrency integration tests using Umbraco's actual
/// <see cref="SqlitePreferDeferredTransactionsConnection"/> wrapper (<c>BEGIN DEFERRED</c>)
/// to prove both reproduction of <c>SQLITE_BUSY_SNAPSHOT</c> without write promotion and
/// 100% concurrency reliability with <see cref="MerchelloEfCoreScopeExtensions.ExecuteWriteWithContextAsync{T}"/>.
/// </summary>
public class SqliteWriteConcurrencyStressTests : IDisposable
{
    private readonly List<string> _tempDbPaths = [];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        foreach (var path in _tempDbPaths)
        {
            TryDeleteFile(path);
            TryDeleteFile(path + "-wal");
            TryDeleteFile(path + "-shm");
        }
    }

    [Fact]
    public async Task DeferredTransactions_WithoutWritePromotion_ReproducesSqliteBusySnapshot()
    {
        var dbPath = await CreateMigratedWalDatabaseAsync(includeUmbracoLockTable: true, seedMerchelloLockRow: true);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 1
        }.ToString();

        var busyFailures = new ConcurrentBag<SqliteException>();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 8 concurrent threads running BEGIN DEFERRED + SELECT + delay + INSERT without write promotion.
        // Once thread A commits while thread B holds WAL snapshot V, thread B's INSERT must fail with SQLITE_BUSY_SNAPSHOT (5 / 517).
        var tasks = Enumerable.Range(0, 8).Select(workerId => Task.Run(async () =>
        {
            await startGate.Task;

            for (var round = 0; round < 4; round++)
            {
                try
                {
                    await using var scope = CreateDeferredScope(connectionString);
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        _ = await db.TaxGroups.CountAsync();
                        await Task.Delay(15);

                        db.TaxGroups.Add(new TaxGroup
                        {
                            Id = Guid.NewGuid(),
                            Name = $"Unpromoted-{workerId}-{round}",
                            TaxPercentage = 20m
                        });
                        await db.SaveChangesAsync();
                        return true;
                    });
                    scope.Complete();
                }
                catch (Exception ex)
                {
                    var sqliteEx = FindSqliteException(ex);
                    if (sqliteEx is not null && sqliteEx.SqliteErrorCode == 5)
                    {
                        busyFailures.Add(sqliteEx);
                    }
                }
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        busyFailures.ShouldNotBeEmpty(
            "Expected concurrent BEGIN DEFERRED read-then-write scopes without write promotion to reproduce SQLite Error 5 (SQLITE_BUSY_SNAPSHOT).");
    }

    [Fact]
    public async Task ExecuteWriteWithContextAsync_Under24ThreadConcurrentReadWriteLoad_Succeeds100Percent()
    {
        var dbPath = await CreateMigratedWalDatabaseAsync(includeUmbracoLockTable: true, seedMerchelloLockRow: true);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 10
        }.ToString();

        const int writerThreads = 24;
        const int roundsPerWriter = 8;
        const int expectedWrites = writerThreads * roundsPerWriter;

        var completedWrites = 0;
        var completedReads = 0;
        var writeErrors = new ConcurrentBag<Exception>();
        var readErrors = new ConcurrentBag<Exception>();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readersCts = new CancellationTokenSource();

        var stopwatch = Stopwatch.StartNew();

        // 24 concurrent writers x 8 rounds = 192 overlapping read-then-write scopes using ExecuteWriteWithContextAsync
        // Runs with Umbraco's default SQLite pipeline (PRAGMA busy_timeout = 0, relying on Microsoft.Data.Sqlite CommandTimeout).
        var writerTasks = Enumerable.Range(0, writerThreads).Select(workerId => Task.Run(async () =>
        {
            await startGate.Task;

            for (var round = 0; round < roundsPerWriter; round++)
            {
                try
                {
                    await using var scope = CreateDeferredScope(connectionString);
                    await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        _ = await db.TaxGroups.AsNoTracking().CountAsync();

                        db.TaxGroups.Add(new TaxGroup
                        {
                            Id = Guid.NewGuid(),
                            Name = $"Promoted-{workerId}-{round}",
                            TaxPercentage = 10m + (round % 10)
                        });
                        await db.SaveChangesAsync();
                        return true;
                    });
                    scope.Complete();
                    Interlocked.Increment(ref completedWrites);
                }
                catch (Exception ex)
                {
                    writeErrors.Add(ex);
                }
            }
        })).ToArray();

        // 8 concurrent pure-read workers using plain ExecuteWithContextAsync (no write lock) alongside the writers
        var readerTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await startGate.Task;

            while (!readersCts.IsCancellationRequested)
            {
                try
                {
                    await using var scope = CreateDeferredScope(connectionString);
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        _ = await db.TaxGroups.AsNoTracking().CountAsync(readersCts.Token);
                        return true;
                    });
                    scope.Complete();
                    Interlocked.Increment(ref completedReads);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    readErrors.Add(ex);
                    break;
                }
            }
        })).ToArray();

        startGate.SetResult();
        await Task.WhenAll(writerTasks);
        readersCts.Cancel();
        await Task.WhenAll(readerTasks);
        stopwatch.Stop();

        writeErrors.ShouldBeEmpty(string.Join(Environment.NewLine, writeErrors.Select(e => e.ToString())));
        readErrors.ShouldBeEmpty(string.Join(Environment.NewLine, readErrors.Select(e => e.ToString())));
        completedWrites.ShouldBe(expectedWrites);
        completedReads.ShouldBeGreaterThan(0);
        // A few seconds on a normal machine. No write above waited 10 seconds for the lock, or it would have failed. This
        // limit only has to catch a runaway, so a busy build server cannot fail it.
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60));

        // Verify all 192 rows persisted cleanly and PRAGMA busy_timeout remained at Umbraco's default (0)
        await using (var verifyScope = CreateDeferredScope(connectionString))
        {
            var persistedCount = await verifyScope.ExecuteWithContextAsync(async db =>
            {
                ReadBusyTimeout(db.Database.GetDbConnection()).ShouldBe(0L);
                return await db.TaxGroups.CountAsync(t => t.Name != null && t.Name.StartsWith("Promoted-"));
            });
            verifyScope.Complete();
            persistedCount.ShouldBe(expectedWrites);
        }

        // Verify pure read scopes remain truly concurrent in WAL mode (two simultaneous open read transactions)
        var reader1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var concurrentReader1 = Task.Run(async () =>
        {
            await using var scope = CreateDeferredScope(connectionString);
            await scope.ExecuteWithContextAsync(async db =>
            {
                _ = await db.TaxGroups.AsNoTracking().CountAsync();
                reader1Entered.SetResult();
                await reader2Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return true;
            });
            scope.Complete();
        });

        var concurrentReader2 = Task.Run(async () =>
        {
            await reader1Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await using var scope = CreateDeferredScope(connectionString);
            await scope.ExecuteWithContextAsync(async db =>
            {
                _ = await db.TaxGroups.AsNoTracking().CountAsync();
                reader2Entered.SetResult();
                return true;
            });
            scope.Complete();
        });

        await Task.WhenAll(concurrentReader1, concurrentReader2);
    }

    [Fact]
    public async Task EnsureSqliteWriteLockAsync_OnNonSqliteProvider_ExecutesZeroSql()
    {
        var commandCounter = new CountingDbCommandInterceptor();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlServer("Server=(localdb)\\mssqllocaldb;Database=MerchelloNonExistentPassthroughTest;Trusted_Connection=True;")
            .AddInterceptors(commandCounter)
            .Options;

        await using var db = new MerchelloDbContext(options);
        db.Database.IsSqlite().ShouldBeFalse();

        await db.EnsureSqliteWriteLockAsync();

        commandCounter.ExecutedCommands.ShouldBeEmpty();
    }

    [Fact]
    public async Task ExecuteWriteWithContextAsync_NestedCallsSharingTransaction_PromotesOnlyOnce()
    {
        var dbPath = await CreateMigratedWalDatabaseAsync(includeUmbracoLockTable: true, seedMerchelloLockRow: true);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();

        var commandCounter = new CountingDbCommandInterceptor();

        await using var scope = CreateDeferredScope(connectionString, commandCounter);
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            // Nested re-entrant promotion on the exact same ambient DbTransaction
            await db.EnsureSqliteWriteLockAsync();
            await db.EnsureSqliteWriteLockAsync();

            db.TaxGroups.Add(new TaxGroup
            {
                Id = Guid.NewGuid(),
                Name = "NestedReentrant",
                TaxPercentage = 5m
            });
            await db.SaveChangesAsync();
            return true;
        });
        scope.Complete();

        var promotionCommands = commandCounter.ExecutedCommands
            .Where(sql => sql.Contains("UPDATE umbracoLock", StringComparison.OrdinalIgnoreCase))
            .ToList();
        promotionCommands.Count.ShouldBe(1);
    }

    [Fact]
    public async Task EnsureSqliteWriteLockAsync_SelfHealsMissingLockRow_AndSkipsGracefullyWhenTableAbsent()
    {
        // Part A: umbracoLock exists, but Merchello row -9001 was removed (e.g. freshly restored DB)
        var dbWithEmptyLockTable = await CreateMigratedWalDatabaseAsync(includeUmbracoLockTable: true, seedMerchelloLockRow: false);
        var connStrA = new SqliteConnectionStringBuilder
        {
            DataSource = dbWithEmptyLockTable,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();

        await using (var scope = CreateDeferredScope(connStrA))
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.TaxGroups.Add(new TaxGroup
                {
                    Id = Guid.NewGuid(),
                    Name = "SelfHealed",
                    TaxPercentage = 15m
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        await using (var verifyConn = new SqliteConnection(connStrA))
        {
            await verifyConn.OpenAsync();
            await using var cmd = verifyConn.CreateCommand();
            cmd.CommandText = $"SELECT name FROM umbracoLock WHERE id = {MerchelloSqliteLocks.WriteLockId};";
            var lockName = (string?)await cmd.ExecuteScalarAsync();
            lockName.ShouldBe(MerchelloSqliteLocks.WriteLockName);
        }

        // Part B: Isolated SQLite test DB without any umbracoLock table at all
        var dbWithoutLockTable = await CreateMigratedWalDatabaseAsync(includeUmbracoLockTable: false, seedMerchelloLockRow: false);
        var connStrB = new SqliteConnectionStringBuilder
        {
            DataSource = dbWithoutLockTable,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();

        for (var i = 0; i < 2; i++)
        {
            await using var scope = CreateDeferredScope(connStrB);
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.TaxGroups.Add(new TaxGroup
                {
                    Id = Guid.NewGuid(),
                    Name = $"NoLockTable-{i}",
                    TaxPercentage = 12m
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }
    }

    [Fact]
    public void HostedServiceRuntimeGate_IsTransientSqliteLockException_MatchesUmbracoBusyAndLockedCodes()
    {
        HostedServiceRuntimeGate.IsTransientSqliteLockException(new SqliteException("busy", 5)).ShouldBeTrue();
        HostedServiceRuntimeGate.IsTransientSqliteLockException(new SqliteException("locked", 6)).ShouldBeTrue();
        HostedServiceRuntimeGate.IsTransientSqliteLockException(new SqliteException("shared cache locked", 6, 262)).ShouldBeTrue();
        HostedServiceRuntimeGate.IsTransientSqliteLockException(new SqliteException("shared cache locked", 262)).ShouldBeTrue();
        HostedServiceRuntimeGate.IsTransientSqliteLockException(new SqliteException("constraint", 19)).ShouldBeFalse();
    }

    [Fact]
    public async Task SqliteMigrationProvider_MigrateAsync_SeedsUmbracoLockRowIdempotently()
    {
        var dbPath = await CreateMigratedWalDatabaseAsync(includeUmbracoLockTable: true, seedMerchelloLockRow: true);
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();

        // Run MigrateAsync a second time to verify idempotency
        var optionsMonitor = new Mock<IOptionsMonitor<ConnectionStrings>>();
        optionsMonitor.Setup(x => x.CurrentValue).Returns(new ConnectionStrings
        {
            ConnectionString = connStr,
            ProviderName = "Microsoft.Data.Sqlite"
        });
        var provider = new SqliteMigrationProvider(optionsMonitor.Object, NullLogger<SqliteMigrationProvider>.Instance);
        await provider.MigrateAsync();

        await using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync();

        await using (var walCmd = conn.CreateCommand())
        {
            walCmd.CommandText = "PRAGMA journal_mode;";
            var mode = (string?)await walCmd.ExecuteScalarAsync();
            mode.ShouldBe("wal", StringCompareShould.IgnoreCase);
        }

        await using (var lockCmd = conn.CreateCommand())
        {
            lockCmd.CommandText = $"SELECT COUNT(*) FROM umbracoLock WHERE id = {MerchelloSqliteLocks.WriteLockId} AND name = '{MerchelloSqliteLocks.WriteLockName}';";
            var count = Convert.ToInt32(await lockCmd.ExecuteScalarAsync());
            count.ShouldBe(1);
        }
    }

    private string CreateTempDbPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"merchello-wal-test-{Guid.NewGuid():N}.db");
        _tempDbPaths.Add(path);
        return path;
    }

    private async Task<string> CreateMigratedWalDatabaseAsync(bool includeUmbracoLockTable, bool seedMerchelloLockRow)
    {
        var dbPath = CreateTempDbPath();
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        if (includeUmbracoLockTable)
        {
            await using var setupConn = new SqliteConnection(connStr);
            await setupConn.OpenAsync();
            await using var cmd = setupConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS umbracoLock (
                    id INTEGER NOT NULL PRIMARY KEY,
                    value INTEGER NOT NULL,
                    name TEXT NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var optionsMonitor = new Mock<IOptionsMonitor<ConnectionStrings>>();
        optionsMonitor.Setup(x => x.CurrentValue).Returns(new ConnectionStrings
        {
            ConnectionString = connStr,
            ProviderName = "Microsoft.Data.Sqlite"
        });

        var migrationProvider = new SqliteMigrationProvider(
            optionsMonitor.Object,
            NullLogger<SqliteMigrationProvider>.Instance);
        await migrationProvider.MigrateAsync();

        if (includeUmbracoLockTable && !seedMerchelloLockRow)
        {
            await using var cleanupConn = new SqliteConnection(connStr);
            await cleanupConn.OpenAsync();
            await using var deleteCmd = cleanupConn.CreateCommand();
            deleteCmd.CommandText = $"DELETE FROM umbracoLock WHERE id = {MerchelloSqliteLocks.WriteLockId};";
            await deleteCmd.ExecuteNonQueryAsync();
        }

        return dbPath;
    }

    private static long ReadBusyTimeout(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static SqliteException? FindSqliteException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqliteException)
            {
                return sqliteException;
            }
        }

        return null;
    }

    private static DeferredSqliteEfCoreScope CreateDeferredScope(
        string connectionString,
        DbCommandInterceptor? efCommandInterceptor = null)
        => new(connectionString, efCommandInterceptor);

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp file cleanup
        }
    }

    /// <summary>
    /// Lightweight <see cref="IEfCoreScope{TDbContext}"/> mirroring Umbraco's real runtime SQLite pipeline:
    /// wraps <see cref="SqliteConnection"/> in <see cref="SqlitePreferDeferredTransactionsConnection"/> (<c>BEGIN DEFERRED</c>)
    /// without mutating <c>PRAGMA busy_timeout</c>, and binds EF Core via <c>UseTransaction</c>.
    /// </summary>
    private sealed class DeferredSqliteEfCoreScope : IEfCoreScope<MerchelloDbContext>, IAsyncDisposable
    {
        private readonly SqliteConnection _rawConnection;
        private readonly SqlitePreferDeferredTransactionsConnection _deferredConnection;
        private readonly DbTransaction _transaction;
        private readonly MerchelloDbContext _dbContext;
        private bool _completed;
        private bool _disposed;

        public DeferredSqliteEfCoreScope(
            string connectionString,
            DbCommandInterceptor? efCommandInterceptor = null)
        {
            _rawConnection = new SqliteConnection(connectionString);
            _rawConnection.Open();
            _deferredConnection = new SqlitePreferDeferredTransactionsConnection(_rawConnection);

            // Exact same BEGIN DEFERRED transaction Umbraco starts on its shared NPoco connection,
            // and exact same SetDbConnection(transaction.Connection) + UseTransaction(transaction) pattern as Umbraco EFCoreScope.cs
            _transaction = _deferredConnection.BeginTransaction(IsolationLevel.ReadCommitted);

            var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>()
                .UseSqlite(_transaction.Connection!);
            if (efCommandInterceptor is not null)
            {
                optionsBuilder.AddInterceptors(efCommandInterceptor);
            }

            _dbContext = new MerchelloDbContext(optionsBuilder.Options);
            _dbContext.Database.UseTransaction(_transaction);
        }

        public Guid InstanceId { get; } = Guid.NewGuid();
        public int CreatedThreadId { get; } = Environment.CurrentManagedThreadId;
        public ILockingMechanism Locks => throw new NotSupportedException();
        public IsolatedCaches IsolatedCaches => throw new NotSupportedException();
        public IScopeContext? ScopeContext { get; set; }
        public IScopedNotificationPublisher Notifications => throw new NotSupportedException();
        public RepositoryCacheMode RepositoryCacheMode => RepositoryCacheMode.Unspecified;

        public Task<T> ExecuteWithContextAsync<T>(Func<MerchelloDbContext, Task<T>> method)
            => method(_dbContext);

        public async Task ExecuteWithContextAsync<T>(Func<MerchelloDbContext, Task> method)
            => await method(_dbContext);

        public bool Complete()
        {
            _completed = true;
            return true;
        }

        public void ReadLock(params int[] lockIds) => throw new NotSupportedException();
        public void WriteLock(params int[] lockIds) => throw new NotSupportedException();
        public void EagerReadLock(params int[] lockIds) => throw new NotSupportedException();
        public void EagerWriteLock(params int[] lockIds) => throw new NotSupportedException();
        public void ReadLock(TimeSpan timeout, int lockId) => throw new NotSupportedException();
        public void WriteLock(TimeSpan timeout, int lockId) => throw new NotSupportedException();
        public void EagerReadLock(TimeSpan timeout, int lockId) => throw new NotSupportedException();
        public void EagerWriteLock(TimeSpan timeout, int lockId) => throw new NotSupportedException();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_completed)
                {
                    _transaction.Commit();
                }
                else
                {
                    _transaction.Rollback();
                }
            }
            finally
            {
                _dbContext.Dispose();
                _transaction.Dispose();
                _deferredConnection.Dispose();
                _rawConnection.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_completed)
                {
                    await _transaction.CommitAsync();
                }
                else
                {
                    await _transaction.RollbackAsync();
                }
            }
            finally
            {
                await _dbContext.DisposeAsync();
                await _transaction.DisposeAsync();
                await _deferredConnection.DisposeAsync();
                await _rawConnection.DisposeAsync();
            }
        }
    }

    private sealed class CountingDbCommandInterceptor : DbCommandInterceptor
    {
        public ConcurrentBag<string> ExecutedCommands { get; } = [];

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            ExecutedCommands.Add(command.CommandText);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ExecutedCommands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            ExecutedCommands.Add(command.CommandText);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ExecutedCommands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
