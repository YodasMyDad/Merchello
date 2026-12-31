using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Fails every command of the payment service, or only those that save a payment.
/// </summary>
internal sealed class DatabaseOutage : DbCommandInterceptor
{
    private bool _isRunning;
    private bool _isTotal;

    public void Start(bool isTotal) => (_isRunning, _isTotal) = (true, isTotal);

    public void End() => _isRunning = false;

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        FailWhenDown(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        FailWhenDown(command);
        return ValueTask.FromResult(result);
    }

    private void FailWhenDown(DbCommand command)
    {
        if (_isRunning &&
            (_isTotal || command.CommandText.Replace('[', '"').Replace(']', '"').Contains("INSERT INTO \"merchelloPayments\"", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The database is not available.");
        }
    }
}
