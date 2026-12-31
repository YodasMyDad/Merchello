using System.Text.RegularExpressions;
using Merchello.Core.Data;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Data;

public class TaxRateUpgradeTests
{
    [Fact]
    public async Task TaxRates_StayAsTheyWere_OnSqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        await TaxRateUpgrade.ShouldKeepEverythingAsync(() => CreateDbContext(connection));
    }

    /// <summary>
    /// Changing a column makes EF Core rebuild the table on SQLite, in more than one transaction. A start that is stopped
    /// in between then leaves half an upgrade.
    /// </summary>
    [Fact]
    public void TaxRates_AreWidenedInOneTransaction_OnSqlite()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        using var db = CreateDbContext(connection);
        var (before, widening) = TaxRateUpgrade.FindMigrations(db);

        var script = db.GetService<IMigrator>().GenerateScript(before, widening);

        Regex.Matches(script, @"\bBEGIN\b").Count.ShouldBe(1);
        script.ShouldNotContain("PRAGMA");
        script.ShouldNotContain("DROP TABLE");
    }

    private static MerchelloDbContext CreateDbContext(SqliteConnection connection) => new(
        new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection, b => b.MigrationsAssembly("Merchello.Core.Sqlite"))
            .Options);
}
