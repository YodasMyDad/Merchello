using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.Fulfilment.Services;

/// <summary>
/// Lets chosen database commands fail before they run, as when the connection is lost.
/// </summary>
internal sealed class OrderDatabaseFailure : DbCommandInterceptor
{
    private readonly Lock _lock = new();
    private bool _onlyOrderUpdates;
    private int _pass;
    private int _fail;

    /// <summary>Lets some updates of an order pass, and fails the ones after them.</summary>
    public void FailOrderUpdates(int pass = 0, int fail = 1) => Set(onlyOrderUpdates: true, pass, fail);

    public void FailNextCommands(int count = 1) => Set(onlyOrderUpdates: false, pass: 0, fail: count);

    public void End() => Set(onlyOrderUpdates: false, pass: 0, fail: 0);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    private void Set(bool onlyOrderUpdates, int pass, int fail)
    {
        lock (_lock)
        {
            (_onlyOrderUpdates, _pass, _fail) = (onlyOrderUpdates, pass, fail);
        }
    }

    private void Check(DbCommand command)
    {
        lock (_lock)
        {
            if (_fail == 0 || (_onlyOrderUpdates && !IsOrderUpdate(command.CommandText)))
            {
                return;
            }

            if (_pass > 0)
            {
                _pass--;
                return;
            }

            _fail--;
        }

        throw new InvalidOperationException("The connection to the database was lost.");
    }

    // SQL Server names the table after UPDATE only for a tracked change; a set-based one uses an alias.
    private static bool IsOrderUpdate(string sql) =>
        sql.Contains("UPDATE", StringComparison.Ordinal) &&
        !sql.Contains("UPDLOCK", StringComparison.Ordinal) &&
        (sql.Contains("\"merchelloOrders\"", StringComparison.Ordinal) || sql.Contains("[merchelloOrders]", StringComparison.Ordinal));
}
