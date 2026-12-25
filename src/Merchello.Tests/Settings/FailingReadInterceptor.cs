using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.Settings;

/// <summary>
/// Makes every query on one table fail while <see cref="Error"/> is set.
/// </summary>
internal sealed class FailingReadInterceptor(string table) : DbCommandInterceptor
{
    public Func<Exception>? Error { get; set; }

    /// <summary>How many more queries fail. Unlimited when null.</summary>
    public int? Remaining { get; set; }

    public int Failures { get; private set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (Error != null && Remaining != 0 && command.CommandText.Contains(table, StringComparison.OrdinalIgnoreCase))
        {
            Remaining--;
            Failures++;
            throw Error();
        }

        return ValueTask.FromResult(result);
    }
}
