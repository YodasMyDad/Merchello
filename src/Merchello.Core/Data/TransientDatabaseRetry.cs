using Merchello.Core.Shared.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Data;

/// <summary>
/// Runs a database write again when it lost to another one: a deadlock on SQL Server (error 1205), a lock on SQLite, or
/// rows that changed between the parts of a split query, which EF Core 11 refuses. Nothing was saved in any of these cases.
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
    /// <param name="retriesSqliteLocks">
    /// False when SQLite's own wait for a lock is long enough. Then a lock on SQLite is not tried again.
    /// </param>
    internal static async Task ExecuteAsync(
        Func<Task> operation,
        ILogger logger,
        string operationName,
        CancellationToken cancellationToken,
        bool retriesSqliteLocks = true)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await operation();
                return;
            }
            catch (Exception ex) when (
                attempt < MaxAttempts && (retriesSqliteLocks ? IsTransient(ex) : IsSqlServerDeadlock(ex) || ex is DbQueryConcurrencyException))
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

    /// <summary>
    /// The same for an operation with a result.
    /// </summary>
    internal static async Task<T> ExecuteAsync<T>(
        Func<Task<T>> operation,
        ILogger logger,
        string operationName,
        CancellationToken cancellationToken,
        bool retriesSqliteLocks = true)
    {
        var result = default(T)!;
        Func<Task> runAsync = async () => result = await operation();
        await ExecuteAsync(runAsync, logger, operationName, cancellationToken, retriesSqliteLocks);
        return result;
    }

    internal static bool IsTransient(Exception exception) =>
        IsSqlServerDeadlock(exception) ||
        exception is DbQueryConcurrencyException ||
        HostedServiceRuntimeGate.IsTransientSqliteLockException(exception);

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
