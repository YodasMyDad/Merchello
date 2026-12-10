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

    public static async Task ExecuteLockedAllAsync(
        IEnumerable<Guid> invoiceIds,
        Func<Task> action,
        CancellationToken cancellationToken = default)
    {
        var held = HeldStripes.Value ?? ImmutableHashSet<int>.Empty;
        var stripesToAcquire = invoiceIds
            .Where(id => id != Guid.Empty)
            .Select(GetStripe)
            .Distinct()
            .Where(stripe => !held.Contains(stripe))
            .OrderBy(stripe => stripe)
            .ToArray();

        if (stripesToAcquire.Length == 0)
        {
            await action();
            return;
        }

        var previous = HeldStripes.Value;
        var acquiredCount = 0;
        try
        {
            var nextHeld = previous ?? ImmutableHashSet<int>.Empty;
            for (var i = 0; i < stripesToAcquire.Length; i++)
            {
                await Locks[stripesToAcquire[i]].WaitAsync(cancellationToken);
                acquiredCount++;
                nextHeld = nextHeld.Add(stripesToAcquire[i]);
                HeldStripes.Value = nextHeld;
            }

            await action();
        }
        finally
        {
            HeldStripes.Value = previous;
            for (var i = acquiredCount - 1; i >= 0; i--)
            {
                Locks[stripesToAcquire[i]].Release();
            }
        }
    }

    private static int GetStripe(Guid invoiceId) =>
        (invoiceId.GetHashCode() & int.MaxValue) % Locks.Length;
}
