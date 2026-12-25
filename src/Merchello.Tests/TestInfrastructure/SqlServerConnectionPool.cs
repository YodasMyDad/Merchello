using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Opens connections before a test that starts a lot of work at once. An empty pool opens them one after the other, and on
/// a busy computer that takes longer than the 15 seconds a caller waits. The test would then measure logins, not locks.
/// Does nothing on SQLite.
/// </summary>
public static class SqlServerConnectionPool
{
    /// <summary>The pool holds at most 100; the rest is left for the test itself.</summary>
    private const int Connections = 80;

    public static async Task FillAsync(ServiceTestFixture services)
    {
        await using var db = services.CreateDbContext();
        if (!db.Database.IsSqlServer())
        {
            return;
        }

        var connectionString = db.Database.GetConnectionString();
        List<SqlConnection> connections = [];
        try
        {
            for (var i = 0; i < Connections; i++)
            {
                var connection = new SqlConnection(connectionString);
                connections.Add(connection);
                await connection.OpenAsync();
            }
        }
        finally
        {
            connections.ForEach(c => c.Dispose());
        }
    }
}
