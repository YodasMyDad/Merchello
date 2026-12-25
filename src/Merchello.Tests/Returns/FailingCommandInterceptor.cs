using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.Returns;

/// <summary>
/// Runs an action just before the n-th UPDATE of a table. One batch can hold several updates.
/// </summary>
internal sealed class FailingCommandInterceptor(string table, int occurrence, Action action) : DbCommandInterceptor
{
    // SQL Server names only the alias in a bulk update: UPDATE [m] SET ... FROM [table] AS [m]
    private readonly Regex _update = new(
        $@"UPDATE ""{table}""|UPDATE \[{table}\]|UPDATE \[(\w+)\]\s+SET\s.*?\sFROM \[{table}\] AS \[\1\]",
        RegexOptions.Singleline);

    private int _seen;

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Observe(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Observe(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void Observe(DbCommand command)
    {
        var before = _seen;
        _seen += _update.Count(command.CommandText);
        if (before < occurrence && _seen >= occurrence)
        {
            action();
        }
    }
}
