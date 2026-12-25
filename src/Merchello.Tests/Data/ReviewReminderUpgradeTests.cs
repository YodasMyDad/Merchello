using Merchello.Core.Data;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Merchello.Tests.Data;

public class ReviewReminderUpgradeTests
{
    [Fact]
    public async Task ReviewInvitations_StayAsTheyWere_OnSqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection, b => b.MigrationsAssembly("Merchello.Core.Sqlite"))
            .Options;

        await ReviewReminderUpgrade.ShouldKeepEverythingAsync(() => new MerchelloDbContext(options));
    }
}
