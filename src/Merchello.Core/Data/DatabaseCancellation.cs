using Microsoft.Data.SqlClient;

namespace Merchello.Core.Data;

/// <summary>
/// Tells work that was cancelled from work that failed. SQL Server reports a query that is cancelled while it runs as a
/// <see cref="SqlException"/> ("Operation cancelled by user"), and not always as an <see cref="OperationCanceledException"/>.
/// </summary>
internal static class DatabaseCancellation
{
    // The client itself reports the cancellation, so it has no number of the server
    private const int ClientError = 0;

    /// <summary>
    /// True when <paramref name="cancellationToken"/> was cancelled and <paramref name="exception"/> comes from that. A real
    /// database error stays an error, also when it comes together with a cancellation.
    /// </summary>
    internal static bool IsCausedBy(Exception? exception, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        for (; exception != null; exception = exception.InnerException)
        {
            if (exception is OperationCanceledException ||
                (exception is SqlException sql && sql.Errors.Cast<SqlError>().All(e => e.Number == ClientError)))
            {
                return true;
            }
        }

        return false;
    }
}
