using Merchello.Core.Shared.Locking;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Serializes concurrent standard, vaulted, capture, void, refund, dispute, failure, and webhook payment operations
/// against the same invoice, and everything else that changes it. See <see cref="RequestLock"/>.
/// </summary>
internal static class InvoicePaymentLocks
{
    internal static readonly RequestLock Locks = new(256, holdsBackNotifications: true);

    public static SemaphoreSlim GetLock(Guid invoiceId) => Locks.GetStripe(invoiceId);

    public static Task ExecuteLockedAsync(
        Guid invoiceId,
        Func<Task> action,
        CancellationToken cancellationToken = default,
        ILogger? goOnWhenBusy = null) =>
        Locks.ExecuteAsync(invoiceId, action, cancellationToken, goOnWhenBusy);

    public static Task<T> ExecuteLockedAsync<T>(
        Guid invoiceId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default,
        ILogger? goOnWhenBusy = null) =>
        Locks.ExecuteAsync(invoiceId, action, cancellationToken, goOnWhenBusy);

    public static Task ExecuteLockedAllAsync(
        IEnumerable<Guid> invoiceIds,
        Func<Task> action,
        CancellationToken cancellationToken = default) =>
        Locks.ExecuteAllAsync(invoiceIds, action, cancellationToken);
}
