using Merchello.Core.Shared.Locking;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Serializes B2B account credit-limit evaluations and Purchase Order invoice commitments per customer ID.
/// See <see cref="RequestLock"/>.
/// </summary>
internal static class CustomerCreditLocks
{
    internal static readonly RequestLock Locks = new(128, holdsBackNotifications: false);

    public static Task<T> ExecuteLockedAsync<T>(Guid customerId, Func<Task<T>> action, CancellationToken cancellationToken = default) =>
        Locks.ExecuteAsync(customerId, action, cancellationToken);
}
