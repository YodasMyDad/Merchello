using System.Diagnostics;
using Merchello.Tests.TestInfrastructure;
using Merchello.Tests.TestInfrastructure.Databases;
using Microsoft.Data.SqlClient;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>Test databases of a killed run are removed; databases in use, and everybody else's, are not.</summary>
public class TestDatabaseCleanUpTests
{
    private static readonly Process ThisProcess = Process.GetCurrentProcess();

    [Fact]
    public void Database_is_abandoned_when_the_process_that_made_it_is_gone()
    {
        var mine = TestDatabaseName.Create(ThisProcess);
        var olderProcessWithTheSameId = TestDatabaseName.Create(ThisProcess.Id, ThisProcess.StartTime.AddHours(-1));
        var goneProcess = TestDatabaseName.Create(processId: 999_999_999, ThisProcess.StartTime);

        TestDatabaseName.IsAbandoned(mine, TimeSpan.FromDays(9)).ShouldBeFalse();
        TestDatabaseName.IsAbandoned(olderProcessWithTheSameId, TimeSpan.Zero).ShouldBeTrue();
        TestDatabaseName.IsAbandoned(goneProcess, TimeSpan.Zero).ShouldBeTrue();
    }

    [Fact]
    public void Database_of_another_process_space_is_abandoned_only_after_hours()
    {
        var name = $"{TestDatabaseName.Prefix}00000000_1_1_{Guid.NewGuid():N}";

        TestDatabaseName.IsAbandoned(name, TimeSpan.FromHours(5)).ShouldBeFalse();
        TestDatabaseName.IsAbandoned(name, TimeSpan.FromHours(7)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("Merchello")]
    [InlineData("MerchelloAudit_Tests_")]
    [InlineData("MerchelloAudit_Tests_my own database")]
    [InlineData("MerchelloAudit_B11_stress")]
    public void Database_with_any_other_name_is_never_dropped(string name)
    {
        TestDatabaseName.IsValid(name).ShouldBeFalse();
        TestDatabaseName.IsAbandoned(name, TimeSpan.FromDays(99)).ShouldBeFalse();
    }

    [SqlServerFact]
    [Trait("Category", SqlServerTestCollection.Category)]
    public void Next_start_keeps_a_database_that_is_in_use_even_when_its_process_cannot_be_found()
    {
        // Any other test run on this server may drop an abandoned database at any moment. So the database has the name of a
        // gone process only while the connection is open, and has a name of this process before and after that.
        var safeName = TestDatabaseName.Create(ThisProcess);
        var name = TestDatabaseName.Create(processId: 999_999_999, ThisProcess.StartTime);
        var server = new SqlConnectionStringBuilder(SqlServerTestServer.CreateDatabase());
        SqlServerTestServer.ExecuteOnMaster($"CREATE DATABASE [{safeName}];");
        var database = new SqlConnectionStringBuilder(server.ConnectionString) { InitialCatalog = safeName, Pooling = false };
        try
        {
            using (var owner = new SqlConnection(database.ConnectionString))
            {
                owner.Open();

                // Other test runs make their databases at the same time. Those can lose a deadlock and try again, however often.
                SqlServerTestServer.Execute(owner, "SET DEADLOCK_PRIORITY HIGH;");
                SqlServerTestServer.Execute(owner, $"ALTER DATABASE [{safeName}] MODIFY NAME = [{name}];");
                TestDatabaseName.IsAbandoned(name, TimeSpan.Zero).ShouldBeTrue();

                SqlServerTestServer.DropAbandonedDatabases();

                using var command = new SqlCommand("SELECT DB_NAME();", owner);
                command.ExecuteScalar().ShouldBe(name);
                SqlServerTestServer.Execute(owner, $"ALTER DATABASE [{name}] MODIFY NAME = [{safeName}];");
            }

            // The connection that marks a database as in use belongs to CreateDatabase, not to the test.
            Should.Throw<SqlException>(() => SqlServerTestServer.ExecuteOnMaster($"DROP DATABASE [{server.InitialCatalog}];"));
        }
        finally
        {
            SqlServerTestServer.DropDatabase(database.ConnectionString);
            SqlServerTestServer.DropDatabase(server.ConnectionString);
        }
    }

    /// <summary>Each of the two has a row that the other needs. SQL Server ends the one that is not marked as important.</summary>
    [SqlServerFact]
    [Trait("Category", SqlServerTestCollection.Category)]
    public async Task Command_that_loses_a_deadlock_is_run_again()
    {
        var database = SqlServerTestServer.CreateDatabase();
        try
        {
            await using var winner = new SqlConnection(database);
            await using var loser = new SqlConnection(database);
            await winner.OpenAsync();
            await loser.OpenAsync();
            SqlServerTestServer.Execute(winner, "CREATE TABLE Counters (Id int PRIMARY KEY, Changes int NOT NULL); INSERT INTO Counters VALUES (1, 0), (2, 0);");
            SqlServerTestServer.Execute(winner, "SET DEADLOCK_PRIORITY HIGH; BEGIN TRANSACTION; UPDATE Counters SET Changes += 1 WHERE Id = 1;");

            var command = Task.Run(() => SqlServerTestServer.Execute(
                loser,
                "BEGIN TRANSACTION; UPDATE Counters SET Changes += 1 WHERE Id = 2; UPDATE Counters SET Changes += 1 WHERE Id = 1; COMMIT;"));
            SqlServerTestServer.Execute(
                winner,
                $"""
                DECLARE @tries int = 0;
                WHILE @tries < 600 AND NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE session_id = {loser.ServerProcessId} AND blocking_session_id = @@SPID)
                BEGIN
                    WAITFOR DELAY '00:00:00.1';
                    SET @tries += 1;
                END
                UPDATE Counters SET Changes += 1 WHERE Id = 2;
                COMMIT;
                """);
            await command.WaitAsync(TimeSpan.FromMinutes(1));

            await using var changes = new SqlCommand("SELECT SUM(Changes) FROM Counters;", winner);
            (await changes.ExecuteScalarAsync()).ShouldBe(4);
        }
        finally
        {
            SqlServerTestServer.DropDatabase(database);
        }
    }

    [SqlServerFact]
    [Trait("Category", SqlServerTestCollection.Category)]
    public void Next_start_drops_the_database_of_a_killed_run_and_keeps_the_ones_in_use()
    {
        var inUse = new SqlConnectionStringBuilder(SqlServerTestServer.CreateDatabase());
        var abandoned = TestDatabaseName.Create(processId: 999_999_999, ThisProcess.StartTime);
        SqlServerTestServer.ExecuteOnMaster($"CREATE DATABASE [{abandoned}];");
        try
        {
            SqlServerTestServer.DropAbandonedDatabases();

            Exists(inUse.InitialCatalog).ShouldBeTrue();
            Exists(abandoned).ShouldBeFalse();
        }
        finally
        {
            SqlServerTestServer.DropDatabase(inUse.ConnectionString);
        }

        bool Exists(string name)
        {
            using var connection = new SqlConnection(new SqlConnectionStringBuilder(inUse.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT COUNT(*) FROM sys.databases WHERE name = @name;", connection);
            command.Parameters.AddWithValue("@name", name);
            return (int)command.ExecuteScalar() == 1;
        }
    }
}
