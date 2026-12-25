using Merchello.Tests.TestInfrastructure;
using Merchello.Tests.TestInfrastructure.Databases;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// The fixture's database is built by running every SQL Server migration from empty. These tests check the result.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerMigrationTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task EveryMigration_IsApplied_AndTheModelHasNoPendingChanges()
    {
        await using var db = fixture.Services.CreateDbContext();

        db.Database.IsSqlServer().ShouldBeTrue();
        (await db.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
        (await db.Database.GetAppliedMigrationsAsync()).ShouldBe(db.Database.GetMigrations());
        db.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [SqlServerFact]
    public async Task EveryIndexInTheModel_ExistsWithTheSameUniquenessAndFilter()
    {
        await using var db = fixture.Services.CreateDbContext();
        var actual = await db.Database
            .SqlQueryRaw<IndexRow>(
                """
                SELECT OBJECT_NAME(object_id) AS [Table], name AS [Name], is_unique AS [IsUnique], filter_definition AS [Filter]
                FROM sys.indexes WHERE name IS NOT NULL
                """)
            .ToDictionaryAsync(x => (x.Table, x.Name));

        var problems = new List<string>();
        foreach (var index in db.Model.GetRelationalModel().Tables.SelectMany(t => t.Indexes))
        {
            if (!actual.TryGetValue((index.Table.Name, index.Name), out var row))
            {
                problems.Add($"{index.Table.Name}.{index.Name} is missing");
            }
            else if (row.IsUnique != index.IsUnique || Normalize(row.Filter) != Normalize(index.Filter))
            {
                problems.Add($"{index.Table.Name}.{index.Name}: model unique={index.IsUnique} filter={index.Filter}, database unique={row.IsUnique} filter={row.Filter}");
            }
        }

        problems.ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task PlansAndSubscriptions_StayAsTheyWere()
    {
        using var database = new SqlServerTestDatabase(migrate: false);

        await SellingPlanUpgrade.ShouldKeepEverythingAsync(database.CreateDbContext);
    }

    [SqlServerFact]
    public async Task ReviewInvitations_StayAsTheyWere()
    {
        using var database = new SqlServerTestDatabase(migrate: false);

        await ReviewReminderUpgrade.ShouldKeepEverythingAsync(database.CreateDbContext);
    }

    [SqlServerFact]
    public async Task TaxRates_StayAsTheyWere()
    {
        using var database = new SqlServerTestDatabase(migrate: false);

        await TaxRateUpgrade.ShouldKeepEverythingAsync(database.CreateDbContext);
    }

    /// <summary>SQL Server stores <c>[A] = 0</c> as <c>([A]=(0))</c>.</summary>
    private static string Normalize(string? filter) => (filter ?? string.Empty)
        .Replace("(", string.Empty)
        .Replace(")", string.Empty)
        .Replace(" ", string.Empty)
        .ToUpperInvariant();

    private sealed record IndexRow(string Table, string Name, bool IsUnique, string? Filter);
}
