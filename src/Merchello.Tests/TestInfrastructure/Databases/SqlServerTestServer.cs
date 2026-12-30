using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// Finds the SQL Server the tests may use, and creates and drops throwaway databases on it.
/// </summary>
/// <remarks>
/// The server comes from <see cref="ConnectionStringVariable"/>. Without it the SQL Server tests are skipped, so that a plain
/// <c>dotnet test</c> never uses the developer's own server. When SQL Server was asked for (the variable is set, the run is in
/// CI, or <see cref="ServiceTestFixture.DatabaseVariable"/> is <c>sqlserver</c>) nothing is skipped, and the tests fail without
/// a server. In the last two cases the server is <c>localhost</c> when the variable is not set. The connection string's own
/// database is never opened, and only databases whose name this class made up are ever dropped, so a developer's real
/// databases on the same server are safe.
/// </remarks>
internal static class SqlServerTestServer
{
    public const string ConnectionStringVariable = "MERCHELLO_TEST_SQLSERVER";

    private const int DeadlockVictim = 1205;

    private const string DefaultConnectionString = "Server=localhost;Integrated Security=True;TrustServerCertificate=True";

    private static readonly SetUpRetry Retry = new(attempts: 3, pause: TimeSpan.FromSeconds(5));
    private static readonly Lock ServerCheckLock = new();
    private static bool _isServerChecked;
    private static readonly Process ThisProcess = Process.GetCurrentProcess();
    private static readonly ConcurrentDictionary<string, SqlConnection?> LiveDatabases = [];

    static SqlServerTestServer() => AppDomain.CurrentDomain.ProcessExit += (_, _) => DropLiveDatabases();

    /// <summary>The reason to skip SQL Server tests here, or null when they must run.</summary>
    public static string? SkipReason => GetSkipReason(
        Environment.GetEnvironmentVariable(ConnectionStringVariable),
        Environment.GetEnvironmentVariable("CI"),
        ServiceTestFixture.UsesSqlServer);

    internal static string? GetSkipReason(string? connectionString, string? ci, bool usesSqlServer) =>
        !string.IsNullOrWhiteSpace(connectionString) || string.Equals(ci, "true", StringComparison.OrdinalIgnoreCase) || usesSqlServer
            ? null
            : $"Needs a SQL Server. Set {ConnectionStringVariable} to the connection string of a server where tests may create databases, such as a LocalDB instance.";

    /// <summary>
    /// Creates an empty database with a unique name and returns its connection string.
    /// It is dropped by <see cref="DropDatabase"/>, or else after the last test.
    /// </summary>
    /// <param name="prepare">What else belongs to the set-up. When the server is too busy for it, it starts again on a new database.</param>
    public static string CreateDatabase(Action<string>? prepare = null) => Retry.Run(() =>
    {
        CheckServerOnce();
        var connectionString = CreateNewDatabase();
        prepare?.Invoke(connectionString);
        return connectionString;
    });

    private static string CreateNewDatabase()
    {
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
    internal static void DropAbandonedDatabases()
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
    }

    /// <summary>Until this has succeeded, every new database tries it again.</summary>
    private static void CheckServerOnce()
    {
        lock (ServerCheckLock)
        {
            if (_isServerChecked)
            {
                return;
            }

            try
            {
                CheckLogin();
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or ArgumentException or PlatformNotSupportedException)
            {
                throw new InvalidOperationException(
                    $"SQL Server tests were asked for (CI, {ConnectionStringVariable} or {ServiceTestFixture.DatabaseVariable}) but the server cannot be used: {ex.Message}", ex);
            }

            DropAbandonedDatabases();
            _isServerChecked = true;
        }
    }

    private static void CheckLogin()
    {
        using var connection = new SqlConnection(BuildConnectionString("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE');";
        if (Convert.ToInt32(command.ExecuteScalar()) != 1)
        {
            throw new InvalidOperationException($"the login cannot create databases on '{connection.DataSource}'.");
        }
    }

    internal static void ExecuteOnMaster(string sql)
    {
        using var connection = new SqlConnection(BuildConnectionString("master"));
        connection.Open();
        Execute(connection, sql);
    }

    /// <summary>
    /// Runs a command that makes, renames or drops a database. On a busy server it can lose a deadlock to one of another test
    /// run. SQL Server then undid it, so it is run again.
    /// </summary>
    internal static void Execute(SqlConnection connection, string sql)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = 120;
                command.ExecuteNonQuery();
                return;
            }
            catch (SqlException ex) when (ex.Number == DeadlockVictim && attempt < 12)
            {
                // Not the same pause for everybody, or two test runs meet again.
                Thread.Sleep(Random.Shared.Next(100, 200 + 300 * attempt));
            }
        }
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
