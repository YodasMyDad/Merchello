using System.Collections.Immutable;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Process-local re-entrant striped semaphores that serialize B2B account credit-limit
/// evaluations and Purchase Order invoice commitments per customer ID.
/// Lock hierarchy: CustomerCreditLocks -> BasketCheckoutLocks -> DraftOrderLocks -> InvoicePaymentLocks.
/// </summary>
internal static class CustomerCreditLocks
{
    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly AsyncLocal<ImmutableHashSet<int>?> HeldStripes = new();

    public static async Task<T> ExecuteLockedAsync<T>(
        Guid customerId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        if (customerId == Guid.Empty)
        {
            return await action();
        }

        var stripe = GetStripe(customerId);
        var held = HeldStripes.Value;
        if (held != null && held.Contains(stripe))
        {
            return await action();
        }

        var semaphore = Stripes[stripe];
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

    private static int GetStripe(Guid customerId) =>
        (customerId.GetHashCode() & int.MaxValue) % Stripes.Length;
}
