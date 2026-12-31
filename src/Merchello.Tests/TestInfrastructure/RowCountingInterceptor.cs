using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>Records how many rows EF Core read from the database, for each query that it read to the end.</summary>
internal sealed class RowCountingInterceptor : DbCommandInterceptor
{
    private readonly ConcurrentQueue<(string Sql, int Rows)> _reads = new();

    /// <summary>The number of rows of every query that names this table, in order.</summary>
    public List<int> RowsFrom(string table) =>
        _reads.Where(r => r.Sql.Contains(table, StringComparison.OrdinalIgnoreCase)).Select(r => r.Rows).ToList();

    public override InterceptionResult DataReaderDisposing(
        DbCommand command,
        DataReaderDisposingEventData eventData,
        InterceptionResult result)
    {
        // The last read finds no row.
        _reads.Enqueue((command.CommandText, Math.Max(0, eventData.ReadCount - 1)));
        return result;
    }
}
