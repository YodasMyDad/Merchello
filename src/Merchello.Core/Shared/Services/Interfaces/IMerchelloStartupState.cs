namespace Merchello.Core.Shared.Services.Interfaces;

/// <summary>
/// Tracks Merchello startup step completion and in-flight database migrations for the current host lifecycle.
/// </summary>
public interface IMerchelloStartupState
{
    /// <summary>
    /// True while Merchello EF Core migrations are actively running.
    /// </summary>
    bool IsMigrating { get; }

    /// <summary>
    /// True when the latest Merchello migration attempt failed.
    /// </summary>
    bool MigrationFailed { get; }

    /// <summary>
    /// True once Merchello migrations have completed successfully in the current host lifecycle.
    /// </summary>
    bool MigrationCompleted { get; }

    /// <summary>
    /// Marks the start of a migration run. Dispose the returned handle in a finally block when done.
    /// </summary>
    IDisposable BeginMigration();

    /// <summary>
    /// Marks migrations as having completed successfully.
    /// </summary>
    void MarkMigrationSucceeded();

    /// <summary>
    /// Marks migrations as having failed.
    /// </summary>
    void MarkMigrationFailed();

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for any in-flight migration to finish.
    /// Returns true if no migration is running when the wait ends; false if still migrating on timeout.
    /// </summary>
    Task<bool> WaitForMigrationAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the named startup step has already completed in the current host lifecycle.
    /// </summary>
    bool IsStepCompleted(string stepName);

    /// <summary>
    /// Marks the named startup step as completed in the current host lifecycle.
    /// </summary>
    void MarkStepCompleted(string stepName);

    /// <summary>
    /// Resets per-boot startup completion and migration status flags (for example during an in-process restart).
    /// </summary>
    void Reset();
}
