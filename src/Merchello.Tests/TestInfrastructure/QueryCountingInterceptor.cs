using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>Counts the SELECT queries that EF Core sends to the database.</summary>
internal sealed class QueryCountingInterceptor : DbCommandInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Reset() => Volatile.Write(ref _count, 0);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        CountQuery(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        CountQuery(command);
        return ValueTask.FromResult(result);
    }

    private void CountQuery(DbCommand command)
    {
        if (command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase) &&
            !command.CommandText.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _count);
        }
    }
}
