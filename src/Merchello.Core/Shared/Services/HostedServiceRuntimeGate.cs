using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.Shared.Services;

/// <summary>
/// Helper for hosted services that must not execute before Umbraco reaches RuntimeLevel.Run.
/// </summary>
public static class HostedServiceRuntimeGate
{
    private const int DefaultSqliteLockRetryAttempts = 4;

    /// <summary>
    /// Executes a hosted service loop with ambient execution-context flow suppressed.
    /// This prevents AsyncLocal scope state from leaking across background workers.
    /// </summary>
    public static Task RunIsolatedAsync(
        Func<CancellationToken, Task> run,
        CancellationToken cancellationToken)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(() => run(cancellationToken));
        }
    }

    /// <summary>
    /// Waits until Umbraco runtime level is Run, or returns false if cancellation is requested first.
    /// </summary>
    public static async Task<bool> WaitForRunLevelAsync(
        IRuntimeState runtimeState,
        ILogger logger,
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (runtimeState.Level == RuntimeLevel.Run)
        {
            return true;
        }

        logger.LogInformation(
            "{ServiceName} waiting for Umbraco runtime level Run (current: {RuntimeLevel})",
            serviceName,
            runtimeState.Level);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));

        while (!cancellationToken.IsCancellationRequested)
        {
            if (runtimeState.Level == RuntimeLevel.Run)
            {
                logger.LogInformation("{ServiceName} detected runtime level Run", serviceName);
                return true;
            }

            try
            {
                await timer.WaitForNextTickAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when the current Umbraco node is permitted to run clustered background jobs
    /// (<see cref="ServerRole.Single"/> or <see cref="ServerRole.SchedulingPublisher"/>), or when
    /// no <see cref="IServerRoleAccessor"/> is registered (e.g., isolated unit tests).
    /// Returns false on <see cref="ServerRole.Subscriber"/> and <see cref="ServerRole.Unknown"/> nodes
    /// so load-balanced read-only replicas never execute duplicate scheduled work.
    /// </summary>
    public static bool IsSchedulingNode(IServerRoleAccessor? serverRoleAccessor)
        => serverRoleAccessor is null ||
           serverRoleAccessor.CurrentServerRole is ServerRole.Single or ServerRole.SchedulingPublisher;

    /// <summary>
    /// Waits until Umbraco reaches <see cref="RuntimeLevel.Run"/> and the current server role permits
    /// running clustered background jobs (<see cref="ServerRole.Single"/> or
    /// <see cref="ServerRole.SchedulingPublisher"/>). Re-checks periodically so failover promotion
    /// activates jobs automatically without restarting the host.
    /// </summary>
    public static async Task<bool> WaitForSchedulingNodeAsync(
        IRuntimeState runtimeState,
        IServerRoleAccessor? serverRoleAccessor,
        ILogger logger,
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!await WaitForRunLevelAsync(runtimeState, logger, serviceName, cancellationToken))
        {
            return false;
        }

        if (IsSchedulingNode(serverRoleAccessor))
        {
            return true;
        }

        logger.LogInformation(
            "{ServiceName} standing by because current Umbraco server role is {ServerRole} (requires Single or SchedulingPublisher).",
            serviceName,
            serverRoleAccessor!.CurrentServerRole);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));

        while (!cancellationToken.IsCancellationRequested)
        {
            if (IsSchedulingNode(serverRoleAccessor))
            {
                logger.LogInformation(
                    "{ServiceName} resuming because Umbraco server role transitioned to {ServerRole}.",
                    serviceName,
                    serverRoleAccessor.CurrentServerRole);
                return true;
            }

            try
            {
                await timer.WaitForNextTickAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether the current node is still permitted to execute a scheduled job cycle.
    /// Returns false when a node is running as a load-balanced subscriber or unknown role.
    /// </summary>
    public static bool ShouldExecuteTick(
        IServerRoleAccessor? serverRoleAccessor,
        ILogger logger,
        string serviceName)
    {
        if (IsSchedulingNode(serverRoleAccessor))
        {
            return true;
        }

        logger.LogDebug(
            "{ServiceName} skipping cycle on non-scheduling server role {ServerRole}.",
            serviceName,
            serverRoleAccessor!.CurrentServerRole);
        return false;
    }

    /// <summary>
    /// Executes an operation and retries transient SQLite lock failures.
    /// For non-SQLite providers, exceptions flow through without retry.
    /// </summary>
    public static async Task ExecuteWithSqliteLockRetryAsync(
        Func<Task> operation,
        ILogger logger,
        string operationName,
        CancellationToken cancellationToken,
        int maxAttempts = DefaultSqliteLockRetryAttempts)
    {
        await ExecuteWithSqliteLockRetryAsync(
            async () =>
            {
                await operation();
                return true;
            },
            logger,
            operationName,
            cancellationToken,
            maxAttempts);
    }

    /// <summary>
    /// Executes an operation and retries transient SQLite lock failures.
    /// For non-SQLite providers, exceptions flow through without retry.
    /// </summary>
    public static async Task<T> ExecuteWithSqliteLockRetryAsync<T>(
        Func<Task<T>> operation,
        ILogger logger,
        string operationName,
        CancellationToken cancellationToken,
        int maxAttempts = DefaultSqliteLockRetryAttempts)
    {
        var attempts = Math.Max(1, maxAttempts);

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await operation();
            }
            catch (Exception ex) when (IsTransientSqliteLockException(ex) && attempt < attempts)
            {
                var delay = GetSqliteLockRetryDelay(attempt);
                logger.LogWarning(
                    ex,
                    "SQLite lock contention during {OperationName} (attempt {Attempt}/{MaxAttempts}). Retrying in {DelayMs}ms.",
                    operationName,
                    attempt,
                    attempts,
                    (int)delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    public static bool IsTransientSqliteLockException(Exception exception)
    {
        if (exception is DbUpdateException dbUpdateException &&
            dbUpdateException.InnerException is SqliteException dbUpdateSqliteException)
        {
            return dbUpdateSqliteException.SqliteErrorCode is 5 or 6 or 262 ||
                   dbUpdateSqliteException.SqliteExtendedErrorCode is 262 ||
                   dbUpdateSqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   dbUpdateSqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        if (exception is SqliteException sqliteException)
        {
            return sqliteException.SqliteErrorCode is 5 or 6 or 262 ||
                   sqliteException.SqliteExtendedErrorCode is 262 ||
                   sqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   sqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        return exception.InnerException is not null && IsTransientSqliteLockException(exception.InnerException);
    }

    private static TimeSpan GetSqliteLockRetryDelay(int attempt)
        => TimeSpan.FromMilliseconds(Math.Min(1200, 200 * Math.Max(1, attempt)));
}
