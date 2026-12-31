using Merchello.Core.Shared.Locking;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Serializes shipment create/update/status/delete and 3PL shipment/status webhook mutations per <c>OrderId</c>.
/// See <see cref="RequestLock"/>.
/// </summary>
internal static class OrderShipmentLocks
{
    internal static readonly RequestLock Locks = new(128, holdsBackNotifications: true);

    public static Task<T> ExecuteLockedAsync<T>(Guid orderId, Func<Task<T>> action, CancellationToken ct = default) =>
        Locks.ExecuteAsync(orderId, action, ct);
}
