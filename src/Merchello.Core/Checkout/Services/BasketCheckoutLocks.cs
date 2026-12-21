using System.Collections.Immutable;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Process-local re-entrant striped semaphores that serialize checkout invoice resolution,
/// invoice creation, and settlement flows per basket ID across standard, direct, saved-card,
/// zero-total, express, widget, and UCP checkout paths.
/// Lock hierarchy: CustomerCreditLocks -> BasketCheckoutLocks -> DraftOrderLocks -> InvoicePaymentLocks.
/// </summary>
internal static class BasketCheckoutLocks
{
    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly AsyncLocal<ImmutableHashSet<int>?> HeldStripes = new();

    public static async Task<T> ExecuteLockedAsync<T>(
        Guid basketId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        if (basketId == Guid.Empty)
        {
            return await action();
        }

        var stripe = GetStripe(basketId);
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

    public static Task ExecuteLockedAsync(
        Guid basketId,
        Func<Task> action,
        CancellationToken cancellationToken = default) =>
        ExecuteLockedAsync(
            basketId,
            async () =>
            {
                await action();
                return true;
            },
            cancellationToken);

    private static int GetStripe(Guid basketId) =>
        (basketId.GetHashCode() & int.MaxValue) % Stripes.Length;
}
