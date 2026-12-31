using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Asks SQL Server again and again who waits for the locks of one session, directly or behind another waiting session.
/// Unlike a time limit, this gives the same answer on a busy computer.
/// </summary>
public sealed class SqlServerLockWatcher : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SqlConnection _connection;
    private readonly int _sessionId;
    private readonly Task _watching;
    private int _mostWaiting;

    private SqlServerLockWatcher(SqlConnection connection, int sessionId)
    {
        _connection = connection;
        _sessionId = sessionId;
        _watching = Task.Run(WatchAsync);
    }

    /// <summary>The most sessions that waited at the same moment.</summary>
    public int MostWaiting => Volatile.Read(ref _mostWaiting);

    /// <param name="holder">Its connection must be open, in the transaction that holds the locks.</param>
    public static async Task<SqlServerLockWatcher> StartAsync(DbContext holder)
    {
        var sessionId = await holder.Database.SqlQueryRaw<int>("SELECT CAST(@@SPID AS int) AS Value").SingleAsync();
        var connection = new SqlConnection(holder.Database.GetConnectionString());
        await connection.OpenAsync();
        return new SqlServerLockWatcher(connection, sessionId);
    }

    /// <summary>Waits until at least one session waits for a lock.</summary>
    public async Task WaitForFirstAsync()
    {
        while (MostWaiting == 0)
        {
            if (_watching.IsCompleted)
            {
                await _watching;
                throw new InvalidOperationException("The watcher has stopped.");
            }

            await Task.Delay(10);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _watching;
        await _connection.DisposeAsync();
        _stop.Dispose();
    }

    private async Task WatchAsync()
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = """
            WITH waiting AS (
                SELECT session_id, 1 AS depth FROM sys.dm_exec_requests
                WHERE blocking_session_id = @holder AND wait_type LIKE 'LCK%'
                UNION ALL
                SELECT r.session_id, w.depth + 1 FROM sys.dm_exec_requests r
                INNER JOIN waiting w ON r.blocking_session_id = w.session_id
                WHERE r.wait_type LIKE 'LCK%' AND w.depth < 10)
            SELECT COUNT(DISTINCT session_id) FROM waiting
            """;
        command.Parameters.AddWithValue("@holder", _sessionId);
        while (!_stop.IsCancellationRequested)
        {
            var waiting = (int)(await command.ExecuteScalarAsync())!;
            Volatile.Write(ref _mostWaiting, Math.Max(MostWaiting, waiting));
            await Task.Delay(10);
        }
    }
}
