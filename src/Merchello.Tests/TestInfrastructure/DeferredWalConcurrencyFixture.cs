using System.Data;
using System.Data.Common;
using Merchello.Core.Data;
using Merchello.Core.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Persistence.Sqlite.Services;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// S14-05: Reusable file-backed SQLite WAL concurrency harness using Umbraco's real
/// <see cref="SqlitePreferDeferredTransactionsConnection"/> (<c>BEGIN DEFERRED</c>) and
/// <c>umbracoLock</c> row <c>-9001</c> (<see cref="MerchelloSqliteLocks.WriteLockId"/>).
/// Unlike <see cref="ServiceTestFixture"/> / <c>TestEfCoreScopeProviderProxy</c> (which eagerly serialize
/// transactions on <c>CreateScope()</c>), this fixture opens independent pooled WAL connections per scope so
/// concurrent threads truly overlap until SQLite lock promotion or optimistic concurrency runs.
/// </summary>
public sealed class DeferredWalConcurrencyFixture : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private bool _disposed;

    private DeferredWalConcurrencyFixture(string dbPath, string connectionString)
    {
        _dbPath = dbPath;
        _connectionString = connectionString;
        ScopeProvider = new DeferredWalEfCoreScopeProvider(connectionString);
    }

    public IEFCoreScopeProvider<MerchelloDbContext> ScopeProvider { get; }

    public static async Task<DeferredWalConcurrencyFixture> CreateAsync(int defaultTimeoutSeconds = 10)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"merchello-wal-race-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = defaultTimeoutSeconds
        }.ToString();

        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connectionString, b => b.MigrationsAssembly(typeof(SqliteMigrationProvider).Assembly.FullName))
            .Options;

        await using (var db = new MerchelloDbContext(options))
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            await db.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL;");
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "umbracoLock" (
                    "id" INTEGER NOT NULL CONSTRAINT "PK_umbracoLock" PRIMARY KEY,
                    "value" INTEGER NOT NULL,
                    "name" TEXT NOT NULL
                );
                """);
            await db.Database.ExecuteSqlRawAsync(
                $"""
                INSERT OR IGNORE INTO "umbracoLock" ("id", "value", "name")
                VALUES ({MerchelloSqliteLocks.WriteLockId}, 1, '{MerchelloSqliteLocks.WriteLockName}');
                """);
        }

        return new DeferredWalConcurrencyFixture(dbPath, connectionString);
    }

    public MerchelloDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(_connectionString)
            .Options;
        return new MerchelloDbContext(options);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SqliteConnection.ClearAllPools();
        TryDelete(_dbPath);
        TryDelete(_dbPath + "-wal");
        TryDelete(_dbPath + "-shm");
    }

    private static void TryDelete(string path)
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

    private sealed class DeferredWalEfCoreScopeProvider(string connectionString) : IEFCoreScopeProvider<MerchelloDbContext>
    {
        public IEFCoreScope<MerchelloDbContext> CreateScope(
            RepositoryCacheMode repositoryCacheMode = RepositoryCacheMode.Unspecified,
            bool? scopeFileSystems = null)
            => new DeferredWalEfCoreScope(connectionString);

        public IEFCoreScope<MerchelloDbContext> CreateDetachedScope(
            RepositoryCacheMode repositoryCacheMode = RepositoryCacheMode.Unspecified,
            bool? scopeFileSystems = null)
            => new DeferredWalEfCoreScope(connectionString);

        public void AttachScope(IEFCoreScope<MerchelloDbContext> other)
            => throw new NotSupportedException();

        public IEFCoreScope<MerchelloDbContext> DetachScope()
            => throw new NotSupportedException();

        public IScopeContext? AmbientScopeContext => null;
    }

    private sealed class DeferredWalEfCoreScope : IEFCoreScope<MerchelloDbContext>
    {
        private readonly SqliteConnection _rawConnection;
        private readonly SqlitePreferDeferredTransactionsConnection _deferredConnection;
        private readonly DbTransaction _transaction;
        private readonly MerchelloDbContext _dbContext;
        private bool _completed;
        private bool _disposed;

        public DeferredWalEfCoreScope(string connectionString)
        {
            _rawConnection = new SqliteConnection(connectionString);
            _rawConnection.Open();
            _deferredConnection = new SqlitePreferDeferredTransactionsConnection(_rawConnection);
            _transaction = _deferredConnection.BeginTransaction(IsolationLevel.ReadCommitted);

            var options = new DbContextOptionsBuilder<MerchelloDbContext>()
                .UseSqlite(_transaction.Connection!)
                .Options;

            _dbContext = new MerchelloDbContext(options);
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
}
