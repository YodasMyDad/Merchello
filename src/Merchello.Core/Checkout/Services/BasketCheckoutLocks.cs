using Merchello.Core.Shared.Locking;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Serializes checkout invoice resolution, invoice creation, and settlement flows per basket ID across standard, direct,
/// saved-card, zero-total, express, widget, and UCP checkout paths. See <see cref="RequestLock"/>.
/// </summary>
internal static class BasketCheckoutLocks
{
    internal static readonly RequestLock Locks = new(256, holdsBackNotifications: false);

    public static Task<T> ExecuteLockedAsync<T>(Guid basketId, Func<Task<T>> action, CancellationToken cancellationToken = default) =>
        Locks.ExecuteAsync(basketId, action, cancellationToken);

    public static Task ExecuteLockedAsync(Guid basketId, Func<Task> action, CancellationToken cancellationToken = default) =>
        Locks.ExecuteAsync(basketId, action, cancellationToken);
}
