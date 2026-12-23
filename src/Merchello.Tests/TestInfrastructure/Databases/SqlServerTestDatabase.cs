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

        ConnectionString = SqlServerTestServer.CreateDatabase();
        if (migrate)
        {
            CreateMigrationProvider().MigrateAsync().GetAwaiter().GetResult();
            _isMigrated = true;
        }
    }

    public string ConnectionString { get; }

    /// <summary>The migration provider a live SQL Server store uses, pointed at this database.</summary>
    public SqlServerMigrationProvider CreateMigrationProvider()
    {
        var settings = new ConnectionStrings { ConnectionString = ConnectionString, ProviderName = "Microsoft.Data.SqlClient" };
        return new SqlServerMigrationProvider(Mock.Of<IOptionsMonitor<ConnectionStrings>>(m => m.CurrentValue == settings));
    }

    public override void Configure(DbContextOptionsBuilder builder)
        => new SqlServerMigrationProviderSetup().Setup(builder, ConnectionString);

    protected override void DeleteAllRows(MerchelloDbContext db, IReadOnlyCollection<string> tables)
    {
        var used = db.Database.SqlQueryRaw<string>(
                """
                SELECT t.name AS [Value]
                FROM sys.tables t
                WHERE EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1) AND p.rows > 0)
                """)
            .ToList()
            .Intersect(tables, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (used.Count == 0)
        {
            return;
        }

        // WITH CHECK makes SQL Server trust the constraints again, so later tests see normal foreign keys.
        var statements = used.Select(t => $"ALTER TABLE [{t}] NOCHECK CONSTRAINT ALL;")
            .Concat(used.Select(t => $"DELETE FROM [{t}];"))
            .Concat(used.Select(t => $"ALTER TABLE [{t}] WITH CHECK CHECK CONSTRAINT ALL;"));
#pragma warning disable EF1002 // Table names come from EF metadata and sys.tables, not user input
        db.Database.ExecuteSqlRaw(string.Join(Environment.NewLine, statements));
#pragma warning restore EF1002
    }

    protected override void Destroy()
    {
        if (!_isMigrated)
        {
            SqlServerTestServer.DropDatabase(ConnectionString);
            return;
        }

        DeleteAllRows();
        IdleMigratedDatabases.Add(ConnectionString);
    }
}
