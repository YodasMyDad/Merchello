using Umbraco.Cms.Core.Scoping;

namespace Merchello.Composers;

/// <summary>
/// Runs a change of user groups during the start of the site with the database write lock taken first.
/// </summary>
/// <remarks>
/// Umbraco's user group service reads before it writes in one transaction. On SQLite such a transaction cannot start to
/// write when another connection has written after its first read, for example uSync's background start: it only waits
/// until its time runs out. A transaction that starts with a write cannot get into that position.
/// </remarks>
internal static class StartupUserGroupUpdate
{
    /// <summary>Shorter than the time limit of a start-up step, so that the step fails with a clear error and is repeated.</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Keeps the changes only when <paramref name="update"/> returns true. Without a scope provider it only runs the update.
    /// </summary>
    public static async Task<bool> RunAsync(ICoreScopeProvider? coreScopeProvider, Func<Task<bool>> update)
    {
        if (coreScopeProvider == null)
        {
            return await update();
        }

        using var scope = coreScopeProvider.CreateCoreScope();
        scope.EagerWriteLock(LockTimeout, Umbraco.Cms.Core.Constants.Locks.KeyValues);

        var updated = await update();
        if (updated)
        {
            scope.Complete();
        }

        return updated;
    }
}
