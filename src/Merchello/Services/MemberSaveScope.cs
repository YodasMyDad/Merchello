using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Infrastructure.Scoping;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Merchello.Services;

/// <summary>
/// When Umbraco saves a member, and when it updates the relations of that member afterwards, it reads first and writes later in
/// the same transaction. SQLite refuses that write for good once somebody else has written in between, and Umbraco then tries
/// again for minutes while the shopper waits. Taking the write lock before the first read prevents it. SQL Server does not need this.
/// </summary>
public sealed class MemberSaveScope(
    ICoreScopeProvider scopeProvider,
    IScopeAccessor scopeAccessor,
    IEventAggregator eventAggregator,
    IOptionsMonitor<ConnectionStrings> connectionStrings) : IMemberSaveScope
{
    private const string SqliteProviderName = "Microsoft.Data.Sqlite";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public async Task<T> RunAsync<T>(Func<Task<T>> save)
    {
        var isSqlite = string.Equals(connectionStrings.CurrentValue.ProviderName, SqliteProviderName, StringComparison.OrdinalIgnoreCase);
        if (!isSqlite || scopeAccessor.AmbientScope != null)
        {
            return await save();
        }

        using var scope = scopeProvider.CreateCoreScope(scopedNotificationPublisher: new LockedPublisher(eventAggregator, scopeProvider));
        scope.EagerWriteLock(LockTimeout, UmbracoConstants.Locks.MemberTree);
        var result = await save();
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Umbraco announces a saved member after its transaction, and what listens starts new ones. This gives them one that has the lock.
    /// </summary>
    private sealed class LockedPublisher(IEventAggregator eventAggregator, ICoreScopeProvider scopeProvider)
        : ScopedNotificationPublisher(eventAggregator)
    {
        protected override void PublishScopedNotifications(IList<INotification> notifications)
        {
            if (notifications.Count == 0)
            {
                return;
            }

            using var scope = scopeProvider.CreateCoreScope();
            scope.EagerWriteLock(LockTimeout, UmbracoConstants.Locks.MemberTree);
            base.PublishScopedNotifications(notifications);
            scope.Complete();
        }
    }
}
