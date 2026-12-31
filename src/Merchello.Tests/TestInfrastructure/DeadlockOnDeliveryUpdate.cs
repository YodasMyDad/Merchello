using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Makes the first update of an outbound delivery fail as a SQL Server deadlock victim, once <paramref name="isDue"/> says so.
/// </summary>
internal sealed class DeadlockOnDeliveryUpdate(Func<bool> isDue) : DbCommandInterceptor
{
    public int Deadlocks { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        FailWhenDue(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        FailWhenDue(command);
        return ValueTask.FromResult(result);
    }

    private void FailWhenDue(DbCommand command)
    {
        if (Deadlocks == 0 && command.CommandText.Contains("UPDATE") && command.CommandText.Contains("merchelloOutboundDeliveries") && isDue())
        {
            Deadlocks++;
            throw SqlServerDeadlock.CreateException();
        }
    }
}
