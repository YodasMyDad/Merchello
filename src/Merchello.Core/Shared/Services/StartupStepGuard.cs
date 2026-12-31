using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Shared.Services;

/// <summary>
/// Bounds each Merchello startup step with an explicit timeout, fault isolation, and unobserved-exception
/// cleanup so a hung or failing step can never silently skip subsequent startup handlers.
/// </summary>
public static class StartupStepGuard
{
    public static readonly TimeSpan DefaultStepTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultMigrationTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Runs <paramref name="operation"/> inside an isolated task bounded by <paramref name="timeout"/>.
    /// Returns <see langword="true"/> only when <paramref name="operation"/> finishes within the timeout
    /// and returns <see langword="true"/>; logs an error and returns <see langword="false"/> on timeout or failure.
    /// </summary>
    public static async Task<bool> ExecuteAsync(
        string stepName,
        Func<CancellationToken, Task<bool>> operation,
        ILogger logger,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultStepTimeout;
        var stopwatch = Stopwatch.StartNew();

        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stepCts.CancelAfter(effectiveTimeout);

        Task<bool>? workTask = null;
        try
        {
            // Running on the thread pool isolates AsyncLocal mutations inside a step from leaking to later
            // startup handlers and ensures even synchronous Umbraco calls cannot block past the step timeout.
            workTask = Task.Run(() => operation(stepCts.Token), CancellationToken.None);
            return await workTask.WaitAsync(effectiveTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            CancelAndObserveAbandonedTask(stepCts, workTask);
            logger.LogError(
                "Merchello startup step '{StepName}' timed out after {TimeoutSeconds:F1}s; continuing remaining startup steps.",
                stepName,
                effectiveTimeout.TotalSeconds);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CancelAndObserveAbandonedTask(stepCts, workTask);
            logger.LogError(
                "Merchello startup step '{StepName}' timed out after {TimeoutSeconds:F1}s; continuing remaining startup steps.",
                stepName,
                effectiveTimeout.TotalSeconds);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Merchello startup step '{StepName}' failed after {ElapsedMs}ms; continuing remaining startup steps.",
                stepName,
                stopwatch.ElapsedMilliseconds);
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="exception"/> (or an inner exception) indicates
    /// a missing database table (for example while initial migrations have not yet completed).
    /// </summary>
    public static bool IsMissingTableException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqliteException &&
                sqliteException.SqliteErrorCode == 1 &&
                sqliteException.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (current is SqlException sqlException &&
                (sqlException.Number == 208 ||
                 sqlException.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (current is DbException dbException &&
                (dbException.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
                 dbException.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The same for a missing column: the tables are of an older version, and the migrations have not run yet.
    /// </summary>
    internal static bool IsMissingColumnException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException { Number: 207 } ||
                (current is SqliteException { SqliteErrorCode: 1 } &&
                 current.Message.Contains("no such column", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static void CancelAndObserveAbandonedTask(CancellationTokenSource stepCts, Task? workTask)
    {
        try
        {
            stepCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed
        }

        if (workTask is not null && !workTask.IsCompleted)
        {
            _ = workTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
