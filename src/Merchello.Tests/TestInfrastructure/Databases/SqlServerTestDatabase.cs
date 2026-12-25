using System.Collections.Concurrent;
using Merchello.Core.Data;
using Merchello.Core.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core.Configuration.Models;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// A uniquely named SQL Server database built by the real SQL Server migrations. Building one takes many seconds,
/// so a migrated database is emptied and used again by the next test class. All are dropped after the last test.
/// </summary>
internal sealed class SqlServerTestDatabase : TestDatabase
{
    private static readonly ConcurrentBag<string> IdleMigratedDatabases = [];

    // The same for all databases, because all have the schema of the latest migration.
    private static readonly Lock RowCleanerLock = new();
    private static SqlServerRowCleaner? _rowCleaner;

    private readonly bool _isMigrated;

    /// <param name="migrate">False gives an empty database that is never reused, for tests of the migrations themselves.</param>
    public SqlServerTestDatabase(bool migrate = true)
    {
        if (migrate && IdleMigratedDatabases.TryTake(out var idle))
        {
            ConnectionString = idle;
            _isMigrated = true;
            return;
        }

        ConnectionString = SqlServerTestServer.CreateDatabase(
            migrate ? created => CreateMigrationProvider(created).MigrateAsync().GetAwaiter().GetResult() : null);
        _isMigrated = migrate;
    }

    public string ConnectionString { get; }

    /// <summary>The migration provider a live SQL Server store uses, pointed at this database.</summary>
    public SqlServerMigrationProvider CreateMigrationProvider() => CreateMigrationProvider(ConnectionString);

    private static SqlServerMigrationProvider CreateMigrationProvider(string connectionString)
    {
        var settings = new ConnectionStrings { ConnectionString = connectionString, ProviderName = "Microsoft.Data.SqlClient" };
        return new SqlServerMigrationProvider(Mock.Of<IOptionsMonitor<ConnectionStrings>>(m => m.CurrentValue == settings));
    }

    public override void Configure(DbContextOptionsBuilder builder)
        => new SqlServerMigrationProviderSetup().Setup(builder, ConnectionString);

    protected override void DeleteAllRows(MerchelloDbContext db, IReadOnlyCollection<string> tables)
    {
        lock (RowCleanerLock)
        {
            _rowCleaner ??= new SqlServerRowCleaner(db, tables);
        }

        _rowCleaner.DeleteAllRows(db);
    }

    protected override void Destroy()
    {
        if (!_isMigrated || !IsAsCreated())
        {
            SqlServerTestServer.DropDatabase(ConnectionString);
            return;
        }

        DeleteAllRows();
        IdleMigratedDatabases.Add(ConnectionString);
    }

    /// <summary>
    /// False when a test changed how the database locks or checks its data. The next test class must not get it.
    /// </summary>
    private bool IsAsCreated()
    {
        using var db = CreateDbContext();
        return db.Database.SqlQueryRaw<int>(
            """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_read_committed_snapshot_on = 1)
                          OR EXISTS (SELECT 1 FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1)
                        THEN 0 ELSE 1 END AS [Value]
            """).AsEnumerable().Single() == 1;
    }
}
