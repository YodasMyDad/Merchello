using System.Collections.Immutable;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Process-local re-entrant striped locks for serializing shipment create/update/status/delete
/// and 3PL shipment/status webhook mutations per <c>OrderId</c>.
/// </summary>
internal static class OrderShipmentLocks
{
    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly AsyncLocal<ImmutableHashSet<int>?> HeldStripes = new();

    public static async Task<T> ExecuteLockedAsync<T>(
        Guid orderId,
        Func<Task<T>> action,
        CancellationToken ct = default)
    {
        if (orderId == Guid.Empty)
        {
            return await action();
        }

        var stripe = GetStripe(orderId);
        var held = HeldStripes.Value;
        if (held != null && held.Contains(stripe))
        {
            return await action();
        }

        var semaphore = Stripes[stripe];
        await semaphore.WaitAsync(ct);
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

    private static int GetStripe(Guid orderId) =>
        (orderId.GetHashCode() & int.MaxValue) % Stripes.Length;
}
