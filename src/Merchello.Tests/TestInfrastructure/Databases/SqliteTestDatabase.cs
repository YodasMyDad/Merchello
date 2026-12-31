using System.Collections.Concurrent;
using System.Data;
using Merchello.Core.Data;
using Merchello.Core.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Umbraco.Cms.Persistence.Sqlite.Services;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// SQLite as a live store runs it: a WAL file built by the real migrations, a separate pooled connection for every
/// scope, Umbraco's <c>BEGIN DEFERRED</c> transactions, and the <c>umbracoLock</c> row that
/// <c>ExecuteWriteWithContextAsync</c> uses to take the write lock. Reads in different scopes really overlap, so a
/// read-then-write that forgets the write lock fails here with <c>SQLITE_BUSY</c>, as it would in production.
/// </summary>
internal sealed class SqliteTestDatabase : TestDatabase
{
    private static readonly Lazy<byte[]> MigratedDatabase = new(LoadMigratedDatabase);

    /// <summary>Files that something still had open when their database was destroyed, such as a virus scanner.</summary>
    private static readonly ConcurrentQueue<string> HeldFiles = CreateHeldFiles();

    private readonly string _filePath = NewFilePath();
    private readonly string _connectionString;

    /// <param name="busyTimeoutSeconds">
    /// How long a blocked writer waits before it fails. Production uses 30 seconds; the default is shorter so a
    /// lock-order bug fails the test quickly.
    /// </param>
    public SqliteTestDatabase(int busyTimeoutSeconds = 10)
    {
        File.WriteAllBytes(_filePath, MigratedDatabase.Value);
        _connectionString = BuildConnectionString(_filePath, busyTimeoutSeconds);
    }

    internal string FilePath => _filePath;

    public override void Configure(DbContextOptionsBuilder builder) => builder.UseSqlite(_connectionString);

    /// <summary>Tries once more to delete the files that were still open. Runs when the test process ends.</summary>
    internal static void DeleteHeldFiles()
    {
        for (var left = HeldFiles.Count; left > 0 && HeldFiles.TryDequeue(out var path); left--)
        {
            DeleteOrKeepForLater(path);
        }
    }

    protected override IDbContextTransaction BeginScopeTransaction(MerchelloDbContext db)
    {
        db.Database.OpenConnection();
        var deferredConnection = new SqlitePreferDeferredTransactionsConnection((SqliteConnection)db.Database.GetDbConnection());
        var transaction = deferredConnection.BeginTransaction(IsolationLevel.ReadCommitted);
        return db.Database.UseTransaction(transaction)
            ?? throw new InvalidOperationException("EF Core did not enlist in the deferred SQLite transaction.");
    }

    protected override void DeleteAllRows(MerchelloDbContext db, IReadOnlyCollection<string> tables)
    {
        db.Database.OpenConnection();
        try
        {
            // foreign_keys cannot be changed inside a transaction, so it brackets the one that does the deletes.
            db.Database.ExecuteSqlRaw("PRAGMA foreign_keys = OFF;");
            try
            {
                using var transaction = db.Database.BeginTransaction();
                foreach (var table in tables)
                {
#pragma warning disable EF1002 // Table names come from EF metadata, not user input
                    db.Database.ExecuteSqlRaw($"""DELETE FROM "{table}";""");
#pragma warning restore EF1002
                }

                transaction.Commit();
            }
            finally
            {
                db.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON;");
            }
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }

    protected override void Destroy()
    {
        ClearPool(_connectionString);
        DeleteFiles(_filePath);
    }

    private static string NewFilePath() => Path.Combine(Path.GetTempPath(), $"merchello-tests-{Guid.NewGuid():N}.db");

    private static string BuildConnectionString(string filePath, int busyTimeoutSeconds) => new SqliteConnectionStringBuilder
    {
        DataSource = filePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        ForeignKeys = true,
        DefaultTimeout = busyTimeoutSeconds
    }.ToString();

    /// <summary>
    /// Running every migration takes seconds, so the result is kept next to the test assembly and each database
    /// starts as a copy of it. The file name holds the identity of the compiled model and migrations, so changing
    /// either builds a new one.
    /// </summary>
    private static byte[] LoadMigratedDatabase()
    {
        var model = typeof(MerchelloDbContext).Module.ModuleVersionId;
        var migrations = typeof(SqliteMigrationProvider).Module.ModuleVersionId;
        var cachePath = Path.Combine(AppContext.BaseDirectory, $"migrated-{model:N}-{migrations:N}.db");
        if (File.Exists(cachePath))
        {
            return File.ReadAllBytes(cachePath);
        }

        var filePath = NewFilePath();
        try
        {
            CreateMigratedDatabase(filePath);
            var database = File.ReadAllBytes(filePath);
            PublishToCache(database, cachePath);
            return database;
        }
        finally
        {
            DeleteFiles(filePath);
        }
    }

    private static void CreateMigratedDatabase(string filePath)
    {
        var connectionString = BuildConnectionString(filePath, busyTimeoutSeconds: 30);
        var options = new DbContextOptionsBuilder<MerchelloDbContext>();
        new SqliteMigrationProviderSetup().Setup(options, connectionString);
        using (var db = new MerchelloDbContext(options.Options))
        {
            db.Database.Migrate();
            // Umbraco owns this table; the row is seeded by SqliteMigrationProvider.
            db.Database.ExecuteSqlRaw(
                """
                CREATE TABLE "umbracoLock" (
                    "id" INTEGER NOT NULL CONSTRAINT "PK_umbracoLock" PRIMARY KEY,
                    "value" INTEGER NOT NULL,
                    "name" TEXT NOT NULL
                );
                """);
            db.Database.ExecuteSqlRaw(
                "INSERT INTO \"umbracoLock\" (\"id\", \"value\", \"name\") VALUES ({0}, 1, {1});",
                MerchelloSqliteLocks.WriteLockId,
                MerchelloSqliteLocks.WriteLockName);
            // journal_mode is stored in the file. The checkpoint folds the WAL back so the file is complete.
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode = WAL;");
            db.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
        }

        ClearPool(connectionString);
    }

    private static void PublishToCache(byte[] database, string cachePath)
    {
        // Written under another name first: a test process running next to this one must never read half a file.
        var temporaryPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            foreach (var outdated in Directory.GetFiles(AppContext.BaseDirectory, "migrated-*.db").Where(path => path != cachePath))
            {
                TryDelete(outdated);
            }

            File.WriteAllBytes(temporaryPath, database);
            File.Move(temporaryPath, cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a cache: another process got there first, or the folder is read-only.
            TryDelete(temporaryPath);
        }
    }

    private static void ClearPool(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }

    private static ConcurrentQueue<string> CreateHeldFiles()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            SqliteConnection.ClearAllPools();
            DeleteHeldFiles();
        };
        return [];
    }

    private static void DeleteFiles(string filePath)
    {
        DeleteOrKeepForLater(filePath);
        DeleteOrKeepForLater(filePath + "-wal");
        DeleteOrKeepForLater(filePath + "-shm");
    }

    private static void DeleteOrKeepForLater(string path)
    {
        if (!TryDelete(path))
        {
            HeldFiles.Enqueue(path);
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // On Windows, a file cannot be deleted while a connection or another program has it open.
            return false;
        }
    }
}
