using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// Finds the SQL Server the tests may use, and creates and drops throwaway databases on it.
/// </summary>
/// <remarks>
/// The server comes from <see cref="ConnectionStringVariable"/>, or else <c>localhost</c> with integrated security.
/// A server that was asked for (variable set, or running in CI) must be there: nothing is skipped and the tests fail
/// without it. The connection string's own database is never opened, and only databases whose name this class made up
/// are ever dropped, so a developer's real databases on the same server are safe.
/// </remarks>
internal static class SqlServerTestServer
{
    public const string ConnectionStringVariable = "MERCHELLO_TEST_SQLSERVER";

    private const string DefaultConnectionString = "Server=localhost;Integrated Security=True;TrustServerCertificate=True";

    private static readonly Lazy<string?> UnavailableReason = new(Probe);
    private static readonly Lazy<bool> AbandonedDatabasesDropped = new(DropAbandonedDatabases);
    private static readonly Process ThisProcess = Process.GetCurrentProcess();
    private static readonly ConcurrentDictionary<string, SqlConnection?> LiveDatabases = [];

    static SqlServerTestServer() => AppDomain.CurrentDomain.ProcessExit += (_, _) => DropLiveDatabases();

    /// <summary>True when a missing server must fail the tests instead of skipping them.</summary>
    public static bool IsRequired =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringVariable)) ||
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The reason to skip SQL Server tests here, or null when they must run.</summary>
    public static string? SkipReason => IsRequired || UnavailableReason.Value is not { } reason
        ? null
        : $"No SQL Server for tests: {reason} Set {ConnectionStringVariable} to a server connection string to run them.";

    /// <summary>
    /// Creates an empty database with a unique name and returns its connection string.
    /// It is dropped by <see cref="DropDatabase"/>, or else after the last test.
    /// </summary>
    public static string CreateDatabase()
    {
        if (UnavailableReason.Value is { } reason)
        {
            throw new InvalidOperationException(
                $"SQL Server tests are required here (CI, or {ConnectionStringVariable} is set) but the server cannot be used: {reason}");
        }

        _ = AbandonedDatabasesDropped.Value;

        var databaseName = TestDatabaseName.Create(ThisProcess);
        LiveDatabases[databaseName] = null;
        ExecuteOnMaster($"CREATE DATABASE [{databaseName}];");
        // Simple recovery and delayed durability keep a throwaway database from waiting on the log disk. Query Store only
        // records statistics about queries, which costs time and which nobody reads here.
        ExecuteOnMaster(
            $"""
            ALTER DATABASE [{databaseName}] SET RECOVERY SIMPLE;
            ALTER DATABASE [{databaseName}] SET DELAYED_DURABILITY = FORCED;
            ALTER DATABASE [{databaseName}] SET QUERY_STORE = OFF;
            """);

        // While this connection is open, SQL Server refuses to let another test run drop the database as abandoned.
        var connectionString = BuildConnectionString(databaseName);
        var inUse = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        LiveDatabases[databaseName] = inUse;
        inUse.Open();
        return connectionString;
    }

    public static void DropDatabase(string connectionString)
    {
        using (var connection = new SqlConnection(connectionString))
        {
            SqlConnection.ClearPool(connection);
        }

        Drop(new SqlConnectionStringBuilder(connectionString).InitialCatalog);
    }

    private static void Drop(string databaseName)
    {
        if (!TestDatabaseName.IsValid(databaseName))
        {
            throw new InvalidOperationException($"Refusing to drop '{databaseName}': it was not created by {nameof(SqlServerTestServer)}.");
        }

        if (LiveDatabases.TryGetValue(databaseName, out var inUse))
        {
            inUse?.Dispose();
        }

        ExecuteOnMaster(
            $"""
            IF DB_ID(N'{databaseName}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{databaseName}];
            END
            """);
        LiveDatabases.TryRemove(databaseName, out _);
    }

    /// <summary>Drops every database this process created. <see cref="CleanUpTestFramework"/> calls it after the last test.</summary>
    public static void DropLiveDatabases()
    {
        if (LiveDatabases.IsEmpty)
        {
            return;
        }

        SqlConnection.ClearAllPools();
        foreach (var databaseName in LiveDatabases.Keys)
        {
            try
            {
                Drop(databaseName);
            }
            catch (SqlException)
            {
                // A later test run removes it (DropAbandonedDatabases).
            }
        }
    }

    /// <summary>
    /// Removes databases left by a test process that was killed before it could clean up. It runs before the first
    /// database is made. A database whose process may still run stays (see <see cref="TestDatabaseName"/>), and so does
    /// one that anybody is connected to: unlike <see cref="Drop"/>, this never closes the connections of others.
    /// </summary>
    internal static bool DropAbandonedDatabases()
    {
        List<string> abandoned = [];
        using (var connection = new SqlConnection(BuildConnectionString("master")))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name, DATEDIFF(MINUTE, create_date, GETDATE()) FROM sys.databases WHERE LEFT(name, LEN(@prefix)) = @prefix;";
            command.Parameters.AddWithValue("@prefix", TestDatabaseName.Prefix);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (TestDatabaseName.IsAbandoned(reader.GetString(0), TimeSpan.FromMinutes(reader.GetInt32(1))))
                {
                    abandoned.Add(reader.GetString(0));
                }
            }
        }

        foreach (var databaseName in abandoned)
        {
            try
            {
                ExecuteOnMaster($"DROP DATABASE [{databaseName}];");
            }
            catch (SqlException)
            {
                // It is in use after all, or another test process is dropping it at the same moment.
            }
        }

        return true;
    }

    private static string? Probe()
    {
        try
        {
            using var connection = new SqlConnection(BuildConnectionString("master"));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE');";
            return Convert.ToInt32(command.ExecuteScalar()) == 1
                ? null
                : $"the login cannot create databases on '{connection.DataSource}'.";
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or ArgumentException or PlatformNotSupportedException)
        {
            return ex.Message.TrimEnd('.') + ".";
        }
    }

    internal static void ExecuteOnMaster(string sql)
    {
        using var connection = new SqlConnection(BuildConnectionString("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        command.ExecuteNonQuery();
    }

    private static string BuildConnectionString(string databaseName)
    {
        var configured = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        var builder = new SqlConnectionStringBuilder(string.IsNullOrWhiteSpace(configured) ? DefaultConnectionString : configured)
        {
            InitialCatalog = databaseName
        };
        if (string.IsNullOrWhiteSpace(configured))
        {
            builder.ConnectTimeout = 5;
        }

        return builder.ConnectionString;
    }
}
