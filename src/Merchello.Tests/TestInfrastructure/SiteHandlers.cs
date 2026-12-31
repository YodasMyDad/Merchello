using System.Collections.Concurrent;
using Umbraco.Cms.Core.Notifications;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The notification handlers that a customer's site adds. A test sets them, and <see cref="ServiceTestFixture.ResetMocks"/>
/// removes them.
/// </summary>
public sealed class SiteHandlers
{
    private readonly ConcurrentDictionary<Type, Func<INotification, CancellationToken, Task>> _handlers = new();

    public void On<TNotification>(Func<TNotification, Task> handle)
        where TNotification : INotification =>
        _handlers[typeof(TNotification)] = (notification, _) => handle((TNotification)notification);

    public void Clear() => _handlers.Clear();

    internal Task HandleAsync<TNotification>(TNotification notification, CancellationToken cancellationToken)
        where TNotification : INotification =>
        _handlers.TryGetValue(typeof(TNotification), out var handle) ? handle(notification, cancellationToken) : Task.CompletedTask;
}
