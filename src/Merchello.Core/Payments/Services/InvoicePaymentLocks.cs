using System.Collections.Immutable;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Shared striped per-invoice semaphores that serialize concurrent standard, vaulted,
/// capture, void, refund, dispute, failure, and webhook payment operations against the same invoice.
/// </summary>
internal static class InvoicePaymentLocks
{
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly AsyncLocal<ImmutableHashSet<int>?> HeldStripes = new();

    public static SemaphoreSlim GetLock(Guid invoiceId) =>
        Locks[GetStripe(invoiceId)];

    public static async Task ExecuteLockedAsync(
        Guid invoiceId,
        Func<Task> action,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            await action();
            return;
        }

        var stripe = GetStripe(invoiceId);
        var held = HeldStripes.Value;
        if (held != null && held.Contains(stripe))
        {
            await action();
            return;
        }

        var semaphore = Locks[stripe];
        await semaphore.WaitAsync(cancellationToken);
        var previous = HeldStripes.Value;
        HeldStripes.Value = (previous ?? ImmutableHashSet<int>.Empty).Add(stripe);
        try
        {
            await action();
        }
        finally
        {
            HeldStripes.Value = previous;
            semaphore.Release();
        }
    }

    public static async Task<T> ExecuteLockedAsync<T>(
        Guid invoiceId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            return await action();
        }

        var stripe = GetStripe(invoiceId);
        var held = HeldStripes.Value;
        if (held != null && held.Contains(stripe))
        {
            return await action();
        }

        var semaphore = Locks[stripe];
        await semaphore.WaitAsync(cancellationToken);
        var previous = HeldStripes.Value;
        HeldStripes.Value = (previous ?? ImmutableHashSet<int>.Empty).Add(stripe);
        try
        {
            return await action();
        }
        finally
        {
            HeldStripes.Value = previous;
            semaphore.Release();
        }
    }

    private static int GetStripe(Guid invoiceId) =>
        (invoiceId.GetHashCode() & int.MaxValue) % Locks.Length;
}
