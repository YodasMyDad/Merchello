using Merchello.Core.Shared.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Data;

/// <summary>
/// Runs a database write again when it lost to another one: a deadlock on SQL Server (error 1205), or a lock on SQLite.
/// Nothing was saved in either case.
/// </summary>
internal static class TransientDatabaseRetry
{
    internal const int MaxAttempts = 5;

    private const int SqlServerDeadlockVictim = 1205;

    /// <summary>
    /// Runs <paramref name="operation"/>, at most <see cref="MaxAttempts"/> times. Any other failure, and the last one,
    /// is thrown.
    /// </summary>
    /// <param name="operation">
    /// The whole read and write. It must create its own scope, start with fresh values each time, and leave
    /// notifications and calls to other systems until afterwards. Do not use it inside another scope: a deadlock has
    /// already undone that one too.
    /// </param>
    internal static async Task ExecuteAsync(
        Func<Task> operation,
        ILogger logger,
        string operationName,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await operation();
                return;
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex))
            {
                // A deadlock is over at once. A SQLite lock lasts as long as the other write.
                var delay = IsSqlServerDeadlock(ex)
                    ? Random.Shared.Next(20, 100) * attempt
                    : 200 * attempt;
                logger.LogWarning(
                    ex,
                    "{OperationName} lost to another database write (attempt {Attempt}/{MaxAttempts}). Trying again in {DelayMs} ms.",
                    operationName,
                    attempt,
                    MaxAttempts,
                    delay);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    internal static bool IsTransient(Exception exception) =>
        IsSqlServerDeadlock(exception) || HostedServiceRuntimeGate.IsTransientSqliteLockException(exception);

    /// <summary>
    /// Looks at the inner exceptions too: EF Core wraps a deadlock in an <see cref="InvalidOperationException"/>.
    /// </summary>
    internal static bool IsSqlServerDeadlock(Exception? exception)
    {
        for (; exception != null; exception = exception.InnerException)
        {
            if (exception is SqlException { Number: SqlServerDeadlockVictim })
            {
                return true;
            }
        }

        return false;
    }
}
