using System.Reflection;
using Merchello.Core.Data;
using Merchello.Core.Sqlite;
using Merchello.Core.SqlServer;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// S14-07: Verifies strict structural parity between Merchello.Core.Sqlite and Merchello.Core.SqlServer
/// EF Core migrations and model snapshots (tables, columns, nullability, PKs, FKs, and indexes).
/// </summary>
[Collection("Integration Tests")]
public class DualProviderMigrationParityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public DualProviderMigrationParityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void S14_07_SqliteAndSqlServer_HaveMatchingMigrationCountAndSuffixOrder()
    {
        var sqliteMigrations = GetMigrationIds(typeof(SqliteMigrationProvider).Assembly);
        var sqlServerMigrations = GetMigrationIds(typeof(SqlServerMigrationProvider).Assembly);

        sqliteMigrations.Count.ShouldBeGreaterThanOrEqualTo(23);
        sqlServerMigrations.Count.ShouldBe(
            sqliteMigrations.Count,
            $"Migration count mismatch: SQLite={sqliteMigrations.Count}, SQL Server={sqlServerMigrations.Count}");

        var sqliteSuffixes = sqliteMigrations.Select(ExtractMigrationSuffix).ToList();
        var sqlServerSuffixes = sqlServerMigrations.Select(ExtractMigrationSuffix).ToList();

        sqliteSuffixes.ShouldBe(
            sqlServerSuffixes,
            "SQLite and SQL Server migration suffixes must match in exact chronological order.");
    }

    [Fact]
    public void S14_07_SqliteAndSqlServer_ModelSnapshots_HaveIdenticalEntitiesPropertiesKeysAndIndexes()
    {
        var sqliteModel = LoadSnapshotModel(typeof(SqliteMigrationProvider).Assembly);
        var sqlServerModel = LoadSnapshotModel(typeof(SqlServerMigrationProvider).Assembly);

        var sqliteEntities = sqliteModel.GetEntityTypes().OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        var sqlServerEntities = sqlServerModel.GetEntityTypes().OrderBy(e => e.Name, StringComparer.Ordinal).ToList();

        sqliteEntities.Select(e => e.Name).ShouldBe(
            sqlServerEntities.Select(e => e.Name),
            "Entity type sets in SQLite and SQL Server model snapshots diverged.");

        var mismatches = new List<string>();

        for (var i = 0; i < sqliteEntities.Count; i++)
        {
            var left = sqliteEntities[i];
            var right = sqlServerEntities[i];

            if (!string.Equals(left.GetTableName(), right.GetTableName(), StringComparison.Ordinal))
            {
                mismatches.Add($"{left.Name}: table name mismatch (SQLite='{left.GetTableName()}', SqlServer='{right.GetTableName()}')");
            }

            // Properties: name, CLR type, nullability, max length
            var leftProps = left.GetProperties()
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => $"{p.Name}:{p.ClrType.FullName}:nullable={p.IsNullable}:maxLen={p.GetMaxLength()}")
                .ToList();
            var rightProps = right.GetProperties()
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => $"{p.Name}:{p.ClrType.FullName}:nullable={p.IsNullable}:maxLen={p.GetMaxLength()}")
                .ToList();

            if (!leftProps.SequenceEqual(rightProps))
            {
                var onlyLeft = leftProps.Except(rightProps).ToList();
                var onlyRight = rightProps.Except(leftProps).ToList();
                mismatches.Add($"{left.Name}: property mismatch. SQLite-only=[{string.Join(", ", onlyLeft)}]; SqlServer-only=[{string.Join(", ", onlyRight)}]");
            }

            // Primary key columns
            var leftPk = left.FindPrimaryKey()?.Properties.Select(p => p.Name).ToList() ?? [];
            var rightPk = right.FindPrimaryKey()?.Properties.Select(p => p.Name).ToList() ?? [];
            if (!leftPk.SequenceEqual(rightPk))
            {
                mismatches.Add($"{left.Name}: PK mismatch (SQLite=[{string.Join(",", leftPk)}], SqlServer=[{string.Join(",", rightPk)}])");
            }

            // Foreign keys
            var leftFks = left.GetForeignKeys()
                .Select(DescribeForeignKey)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            var rightFks = right.GetForeignKeys()
                .Select(DescribeForeignKey)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            if (!leftFks.SequenceEqual(rightFks))
            {
                mismatches.Add($"{left.Name}: FK mismatch. SQLite-only=[{string.Join("; ", leftFks.Except(rightFks))}]; SqlServer-only=[{string.Join("; ", rightFks.Except(leftFks))}]");
            }

            // Indexes (including paired filtered unique indexes)
            var leftIndexes = left.GetIndexes()
                .Select(DescribeIndex)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            var rightIndexes = right.GetIndexes()
                .Select(DescribeIndex)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            if (!leftIndexes.SequenceEqual(rightIndexes))
            {
                mismatches.Add($"{left.Name}: Index mismatch. SQLite-only=[{string.Join("; ", leftIndexes.Except(rightIndexes))}]; SqlServer-only=[{string.Join("; ", rightIndexes.Except(leftIndexes))}]");
            }
        }

        mismatches.ShouldBeEmpty(string.Join(Environment.NewLine, mismatches));
    }

    [Fact]
    public void S14_07_LiveDbContextModel_MatchesModelSnapshotEntityAndTableSet()
    {
        var sqliteSnapshot = LoadSnapshotModel(typeof(SqliteMigrationProvider).Assembly);
        using var dbContext = _fixture.CreateDbContext();

        var liveTables = dbContext.Model.GetEntityTypes()
            .Select(e => e.GetTableName())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        var snapshotTables = sqliteSnapshot.GetEntityTypes()
            .Select(e => e.GetTableName())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        liveTables.ShouldBe(
            snapshotTables,
            "Live MerchelloDbContext table set diverged from MerchelloDbContextModelSnapshot (missing migration?).");
    }

    [Fact]
    public void S14_07_BothProviders_HaveNoPendingModelChanges()
    {
        var sqliteOptions = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(
                "Data Source=:memory:",
                sqlite => sqlite.MigrationsAssembly(typeof(SqliteMigrationProvider).Assembly.GetName().Name))
            .Options;

        using (var sqliteContext = new MerchelloDbContext(sqliteOptions))
        {
            sqliteContext.Database.HasPendingModelChanges().ShouldBeFalse(
                "SQLite MerchelloDbContext has pending EF Core model changes relative to its compiled ModelSnapshot.");
        }

        var sqlServerOptions = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlServer(
                "Server=(localdb)\\MSSQLLocalDB;Database=MerchelloPendingModelCheck;Trusted_Connection=True;",
                sql => sql.MigrationsAssembly(typeof(SqlServerMigrationProvider).Assembly.GetName().Name))
            .Options;

        using var sqlServerContext = new MerchelloDbContext(sqlServerOptions);
        sqlServerContext.Database.HasPendingModelChanges().ShouldBeFalse(
            "SQL Server MerchelloDbContext has pending EF Core model changes relative to its compiled ModelSnapshot.");
    }

    private static List<string> GetMigrationIds(Assembly assembly)
    {
        return assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(Migration).IsAssignableFrom(t))
            .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Cast<string>()
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    private static string ExtractMigrationSuffix(string migrationId)
    {
        var idx = migrationId.IndexOf('_');
        return idx >= 0 ? migrationId[(idx + 1)..] : migrationId;
    }

    private static IModel LoadSnapshotModel(Assembly assembly)
    {
        var snapshotType = assembly.GetTypes()
            .Single(t => !t.IsAbstract && typeof(ModelSnapshot).IsAssignableFrom(t));
        var snapshot = (ModelSnapshot)Activator.CreateInstance(snapshotType, nonPublic: true)!;
        return snapshot.Model;
    }

    private static string DescribeForeignKey(IForeignKey fk)
    {
        var depCols = string.Join(",", fk.Properties.Select(p => p.Name));
        var prinCols = string.Join(",", fk.PrincipalKey.Properties.Select(p => p.Name));
        return $"{fk.PrincipalEntityType.Name}({prinCols})<-({depCols}):delete={fk.DeleteBehavior}:unique={fk.IsUnique}";
    }

    private static string DescribeIndex(IIndex index)
    {
        var cols = string.Join(",", index.Properties.Select(p => p.Name));
        var filter = NormalizeFilter(index.GetFilter());

        // EF Core's SQL Server provider automatically appends `Col IS NOT NULL` to unique indexes
        // on nullable columns because SQL Server treats NULL=NULL in UNIQUE indexes, whereas SQLite
        // natively allows multiple NULLs without a filter. Normalize ONLY that default convention
        // while still asserting exact parity for all explicit multi-store/filtered unique indexes.
        if (index.IsUnique &&
            index.Properties.Count == 1 &&
            index.Properties[0] is IProperty { IsNullable: true } &&
            string.Equals(filter, $"{index.Properties[0].Name} IS NOT NULL", StringComparison.OrdinalIgnoreCase))
        {
            filter = string.Empty;
        }

        return $"cols=[{cols}]:unique={index.IsUnique}:filter={filter}";
    }

    private static string NormalizeFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return string.Empty;
        }

        // Normalize identifier quotes (`[Col]` vs `"Col"`) and whitespace across SQLite & SQL Server
        return string.Join(
            " ",
            filter
                .Replace("[", string.Empty, StringComparison.Ordinal)
                .Replace("]", string.Empty, StringComparison.Ordinal)
                .Replace("\"", string.Empty, StringComparison.Ordinal)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
