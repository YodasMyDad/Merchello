using Merchello.Core.Data;
using Merchello.Core.Data.Handlers;
using Merchello.Core.Sqlite;
using Merchello.Core.SqlServer;
using Merchello.Tests.TestInfrastructure;
using Merchello.Tests.TestInfrastructure.Databases;
using Merchello.Tests.TestInfrastructure.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// The time limit of a migration must also apply to its commands. The connection strings here allow an ordinary command one
/// second, so that a step of three seconds stands for a real step that needs more than the default 30 seconds.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
public class MigrationTimeLimitTests
{
    [SqlServerFact]
    [Trait("Category", SqlServerTestCollection.Category)]
    public async Task SqlServer_AStepLongerThanTheOrdinaryLimit_IsApplied()
    {
        await UseSqlServerAsync(async connectionString =>
        {
            await new SlowSqlServerMigrationProvider(Monitor(connectionString)).MigrateAsync();

            (await CountRunsAsync(connectionString)).ShouldBe(1);

            // An ordinary command on the same connection string still stops after its own second.
            var error = await Should.ThrowAsync<SqlException>(() => ExecuteAsync(connectionString, "WAITFOR DELAY '00:00:03';"));
            error.Number.ShouldBe(-2);
        });
    }

    [SqlServerFact]
    [Trait("Category", SqlServerTestCollection.Category)]
    public async Task SqlServer_TwoServersAtOnce_TheSecondWaitsAndTheStepRunsOnce()
    {
        await UseSqlServerAsync(async connectionString =>
        {
            // Both see the step as pending. The table that the step creates makes a second run fail.
            await Task.WhenAll(
                Task.Run(() => new SlowSqlServerMigrationProvider(Monitor(connectionString)).MigrateAsync()),
                Task.Run(() => new SlowSqlServerMigrationProvider(Monitor(connectionString)).MigrateAsync()));

            (await CountRunsAsync(connectionString)).ShouldBe(1);
        });
    }

    [SqlServerFact]
    [Trait("Category", SqlServerTestCollection.Category)]
    public async Task SqlServer_AStepLongerThanTheMigrationLimit_IsStoppedAndCanBeRepeated()
    {
        await UseSqlServerAsync(async connectionString =>
        {
            var hurried = new SlowSqlServerMigrationProvider(Monitor(connectionString), TimeSpan.FromSeconds(1));
            await Should.ThrowAsync<TimeoutException>(() => hurried.MigrateAsync());
            (await hurried.GetAppliedMigrationsAsync()).ShouldBeEmpty();

            await new SlowSqlServerMigrationProvider(Monitor(connectionString)).MigrateAsync();
            (await CountRunsAsync(connectionString)).ShouldBe(1);
        });
    }

    /// <summary>
    /// It writes every order line, so it gets a limit of its own. The ordinary limit here is too short for any migration.
    /// </summary>
    [SqlServerFact]
    [Trait("Category", SqlServerTestCollection.Category)]
    public async Task SqlServer_TheWideningOfTheTaxRates_HasALongerLimit()
    {
        await UseSqlServerAsync(async connectionString =>
        {
            var options = new DbContextOptionsBuilder<MerchelloDbContext>()
                .UseSqlServer(connectionString, x => x.MigrationsAssembly(typeof(SqlServerMigrationProvider).Assembly.FullName).CommandTimeout(120))
                .Options;
            await using var db = new MerchelloDbContext(options);
            var (before, widening) = TaxRateUpgrade.FindMigrations(db);
            await db.GetService<IMigrator>().MigrateAsync(before);

            var hurried = new SqlServerMigrationProvider(Monitor(connectionString), null, TimeSpan.FromMilliseconds(1));
            await hurried.MigrateAsync();

            (await hurried.GetAppliedMigrationsAsync()).ShouldContain(widening);
        });
    }

    /// <summary>The start-up step around the migrations must not stop them earlier.</summary>
    [Fact]
    public void TheStepAroundTheMigrations_WaitsLongerThanTheLongestMigration()
    {
        var connectionStrings = Monitor("Data Source=:memory:");
        var runtimeState = Mock.Of<IRuntimeState>();
        var logger = NullLogger<RunMerchMigration>.Instance;

        // The first is the one that the container uses.
        foreach (var step in (RunMerchMigration[])
                 [
                     new RunMerchMigration([], connectionStrings, runtimeState, logger, upgradeStateStore: null, startupState: null, scopeProvider: null),
                     new RunMerchMigration([], connectionStrings, runtimeState, logger)
                 ])
        {
            step.TimeLimit.ShouldBeGreaterThan(SqlServerMigrationProvider.LongMigrationTimeout);
        }
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(1, false)]
    public async Task Sqlite_AnotherWriterLongerThanTheOrdinaryLimit_TheMigrationWaitsUpToItsOwnLimit(int limitSeconds, bool isApplied)
    {
        var path = Path.Combine(Path.GetTempPath(), $"merchello-migration-limit-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Default Timeout=1";
        try
        {
            await using var writer = new SqliteConnection(connectionString);
            await writer.OpenAsync();
            await using (var begin = writer.CreateCommand())
            {
                begin.CommandText = "PRAGMA journal_mode=WAL; BEGIN IMMEDIATE; CREATE TABLE Writer (Id INTEGER);";
                await begin.ExecuteNonQueryAsync();
            }

            var release = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4));
                await using var commit = writer.CreateCommand();
                commit.CommandText = "COMMIT;";
                await commit.ExecuteNonQueryAsync();
            });

            var provider = new SlowSqliteMigrationProvider(Monitor(connectionString), TimeSpan.FromSeconds(limitSeconds));
            var error = await Record.ExceptionAsync(() => provider.MigrateAsync());
            await release;

            (error is null).ShouldBe(isApplied, error?.ToString());
            (await provider.GetAppliedMigrationsAsync()).Count.ShouldBe(isApplied ? 1 : 0);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task UseSqlServerAsync(Func<string, Task> test)
    {
        var created = SqlServerTestServer.CreateDatabase();
        try
        {
            await test(new SqlConnectionStringBuilder(created) { CommandTimeout = 1 }.ConnectionString);
        }
        finally
        {
            SqlServerTestServer.DropDatabase(created);
        }
    }

    private static async Task<int> CountRunsAsync(string connectionString) =>
        (int)(await ExecuteAsync(connectionString, $"SELECT COUNT(*) FROM {SlowStepMigration.TableName};"))!;

    private static async Task<object?> ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static IOptionsMonitor<ConnectionStrings> Monitor(string connectionString)
    {
        var monitor = new Mock<IOptionsMonitor<ConnectionStrings>>();
        monitor.SetupGet(x => x.CurrentValue).Returns(new ConnectionStrings { ConnectionString = connectionString });
        return monitor.Object;
    }
}
