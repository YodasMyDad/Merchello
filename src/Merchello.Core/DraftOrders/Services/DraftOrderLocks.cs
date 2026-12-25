using Merchello.Core.Shared.Locking;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// Serializes Draft Order mutations, expirations, inventory hold releases, and hosted checkout invoice claims per draft ID.
/// See <see cref="RequestLock"/>.
/// </summary>
internal static class DraftOrderLocks
{
    internal static readonly RequestLock Locks = new(128, holdsBackNotifications: true);

    public static Task<T> ExecuteLockedAsync<T>(Guid draftOrderId, Func<Task<T>> action, CancellationToken ct = default) =>
        Locks.ExecuteAsync(draftOrderId, action, ct);

    public static Task ExecuteLockedAsync(Guid draftOrderId, Func<Task> action, CancellationToken ct = default) =>
        Locks.ExecuteAsync(draftOrderId, action, ct);
}
