using System.Collections.Concurrent;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Shared.Services;

/// <summary>
/// Thread-safe process-wide coordinator for Merchello startup steps and EF Core migration readiness.
/// </summary>
public sealed class MerchelloStartupState : IMerchelloStartupState
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, byte> _completedSteps = new(StringComparer.Ordinal);
    private TaskCompletionSource<bool>? _migrationFinishedTcs;
    private int _activeMigrations;
    private int _migrationFailed;
    private int _migrationCompleted;

    /// <inheritdoc />
    public bool IsMigrating => Volatile.Read(ref _activeMigrations) > 0;

    /// <inheritdoc />
    public bool MigrationFailed => Volatile.Read(ref _migrationFailed) == 1;

    /// <inheritdoc />
    public bool MigrationCompleted => Volatile.Read(ref _migrationCompleted) == 1;

    /// <inheritdoc />
    public IDisposable BeginMigration()
    {
        lock (_gate)
        {
            if (_activeMigrations == 0)
            {
                _migrationFinishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            Interlocked.Increment(ref _activeMigrations);
            Volatile.Write(ref _migrationFailed, 0);
        }

        return new MigrationScope(this);
    }

    /// <inheritdoc />
    public void MarkMigrationSucceeded()
    {
        Volatile.Write(ref _migrationFailed, 0);
        Volatile.Write(ref _migrationCompleted, 1);
    }

    /// <inheritdoc />
    public void MarkMigrationFailed()
    {
        Volatile.Write(ref _migrationCompleted, 0);
        Volatile.Write(ref _migrationFailed, 1);
    }

    /// <inheritdoc />
    public async Task<bool> WaitForMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!IsMigrating)
        {
            return true;
        }

        var deadlineUtc = DateTime.UtcNow.Add(timeout);

        while (true)
        {
            Task? waitTask;
            lock (_gate)
            {
                if (_activeMigrations == 0)
                {
                    return true;
                }

                waitTask = _migrationFinishedTcs?.Task;
            }

            if (waitTask is null)
            {
                return !IsMigrating;
            }

            var remaining = deadlineUtc - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return !IsMigrating;
            }

            try
            {
                await waitTask.WaitAsync(remaining, cancellationToken);
            }
            catch (TimeoutException)
            {
                return !IsMigrating;
            }
        }
    }

    /// <inheritdoc />
    public bool IsStepCompleted(string stepName) =>
        !string.IsNullOrWhiteSpace(stepName) && _completedSteps.ContainsKey(stepName);

    /// <inheritdoc />
    public void MarkStepCompleted(string stepName)
    {
        if (!string.IsNullOrWhiteSpace(stepName))
        {
            _completedSteps[stepName] = 1;
        }
    }

    /// <inheritdoc />
    public void Reset()
    {
        _completedSteps.Clear();
        Volatile.Write(ref _migrationCompleted, 0);
        Volatile.Write(ref _migrationFailed, 0);
    }

    private void EndMigration()
    {
        TaskCompletionSource<bool>? toComplete = null;
        lock (_gate)
        {
            var remaining = Interlocked.Decrement(ref _activeMigrations);
            if (remaining <= 0)
            {
                Volatile.Write(ref _activeMigrations, 0);
                toComplete = _migrationFinishedTcs;
                _migrationFinishedTcs = null;
            }
        }

        toComplete?.TrySetResult(true);
    }

    private sealed class MigrationScope(MerchelloStartupState owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndMigration();
            }
        }
    }
}
