using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>The first command that has both texts, or a later one, fails as SQL Server fails the victim of a deadlock.</summary>
internal sealed class DeadlockOnce(string text, string verb = "UPDATE", int occurrence = 1) : DbCommandInterceptor
{
    private int _seen;

    public int Count { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        FailOnce(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        FailOnce(command);
        return ValueTask.FromResult(result);
    }

    private void FailOnce(DbCommand command)
    {
        if (Count == 0 && command.CommandText.Contains(verb) && command.CommandText.Contains(text) && ++_seen == occurrence)
        {
            Count++;
            throw SqlServerDeadlock.CreateException();
        }
    }
}
