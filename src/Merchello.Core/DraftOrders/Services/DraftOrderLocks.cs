using System.Collections.Immutable;

namespace Merchello.Core.DraftOrders.Services;

/// <summary>
/// Process-local re-entrant striped locks for serializing Draft Order mutations,
/// expirations, inventory hold releases, and hosted checkout invoice claims per draft ID.
/// </summary>
internal static class DraftOrderLocks
{
    private static readonly SemaphoreSlim[] Stripes =
        Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static readonly AsyncLocal<ImmutableHashSet<int>?> HeldStripes = new();

    public static async Task<T> ExecuteLockedAsync<T>(
        Guid draftOrderId,
        Func<Task<T>> action,
        CancellationToken ct = default)
    {
        var stripe = GetStripe(draftOrderId);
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

    public static Task ExecuteLockedAsync(
        Guid draftOrderId,
        Func<Task> action,
        CancellationToken ct = default) =>
        ExecuteLockedAsync(
            draftOrderId,
            async () =>
            {
                await action();
                return true;
            },
            ct);

    private static int GetStripe(Guid draftOrderId) =>
        (draftOrderId.GetHashCode() & int.MaxValue) % Stripes.Length;
}
