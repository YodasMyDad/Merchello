using System.Collections.Concurrent;

namespace Merchello.Core.Discounts.Services;

/// <summary>
/// Shared ref-counted per-discount semaphore locks that serialize limit-checked discount usage
/// recording across concurrent checkouts and invoice edits without deadlocking when an outer
/// transaction holds the lock across scope commit.
/// </summary>
internal static class DiscountUsageLocks
{
    private static readonly ConcurrentDictionary<Guid, DiscountLockEntry> Locks = new();
    private static readonly Lock TableGuard = new();
    private static readonly AsyncLocal<HeldLockContext?> CurrentHeld = new();

    private sealed class DiscountLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class HeldLockContext
    {
        private readonly Lock _guard = new();
        private readonly HashSet<Guid> _held = [];

        public bool Contains(Guid id)
        {
            lock (_guard)
            {
                return _held.Contains(id);
            }
        }

        public void Add(Guid id)
        {
            lock (_guard)
            {
                _held.Add(id);
            }
        }

        public void Remove(Guid id)
        {
            lock (_guard)
            {
                _held.Remove(id);
            }
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class MultiDiscountLockLease(
        List<(Guid DiscountId, DiscountLockEntry Entry)> acquired,
        HeldLockContext holder) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Release in reverse acquisition order
            for (var i = acquired.Count - 1; i >= 0; i--)
            {
                var (discountId, entry) = acquired[i];
                holder.Remove(discountId);
                ReleaseLockReference(discountId, entry, releaseSemaphore: true);
            }
        }
    }

    /// <summary>
    /// Acquires a per-discount lock. Re-entrant for the same async flow when an outer caller
    /// already holds the lock via <see cref="AcquireLocksAsync"/> or <see cref="AcquireLockAsync"/>.
    /// </summary>
    /// <remarks>
    /// Intentionally non-async so assigning <see cref="CurrentHeld"/> persists in the caller's ExecutionContext.
    /// </remarks>
    public static Task<IDisposable> AcquireLockAsync(Guid discountId, CancellationToken ct)
    {
        if (discountId == Guid.Empty)
        {
            return Task.FromResult<IDisposable>(NoOpDisposable.Instance);
        }

        var holder = CurrentHeld.Value;
        if (holder != null && holder.Contains(discountId))
        {
            return Task.FromResult<IDisposable>(NoOpDisposable.Instance);
        }

        if (holder == null)
        {
            holder = new HeldLockContext();
            CurrentHeld.Value = holder;
        }

        return AcquireSortedCoreAsync([discountId], holder, ct);
    }

    /// <summary>
    /// Acquires locks for all specified discount IDs in deterministic ascending order to prevent
    /// multi-discount lock-order deadlocks. Holds locks until the returned lease is disposed.
    /// </summary>
    /// <remarks>
    /// Intentionally non-async so assigning <see cref="CurrentHeld"/> persists in the caller's ExecutionContext.
    /// </remarks>
    public static Task<IDisposable> AcquireLocksAsync(IEnumerable<Guid> discountIds, CancellationToken ct)
    {
        var holder = CurrentHeld.Value;
        var sortedIds = discountIds
            .Where(id => id != Guid.Empty && (holder == null || !holder.Contains(id)))
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        if (sortedIds.Count == 0)
        {
            return Task.FromResult<IDisposable>(NoOpDisposable.Instance);
        }

        if (holder == null)
        {
            holder = new HeldLockContext();
            CurrentHeld.Value = holder;
        }

        return AcquireSortedCoreAsync(sortedIds, holder, ct);
    }

    private static async Task<IDisposable> AcquireSortedCoreAsync(
        List<Guid> sortedDiscountIds,
        HeldLockContext holder,
        CancellationToken ct)
    {
        var acquired = new List<(Guid DiscountId, DiscountLockEntry Entry)>(sortedDiscountIds.Count);

        try
        {
            foreach (var discountId in sortedDiscountIds)
            {
                if (holder.Contains(discountId))
                {
                    continue;
                }

                DiscountLockEntry entry;
                lock (TableGuard)
                {
                    if (!Locks.TryGetValue(discountId, out entry!))
                    {
                        entry = new DiscountLockEntry();
                        Locks[discountId] = entry;
                    }

                    entry.RefCount++;
                }

                try
                {
                    await entry.Semaphore.WaitAsync(ct);
                    holder.Add(discountId);
                    acquired.Add((discountId, entry));
                }
                catch
                {
                    ReleaseLockReference(discountId, entry, releaseSemaphore: false);
                    throw;
                }
            }

            return acquired.Count == 0
                ? NoOpDisposable.Instance
                : new MultiDiscountLockLease(acquired, holder);
        }
        catch
        {
            for (var i = acquired.Count - 1; i >= 0; i--)
            {
                var (discountId, entry) = acquired[i];
                holder.Remove(discountId);
                ReleaseLockReference(discountId, entry, releaseSemaphore: true);
            }

            throw;
        }
    }

    private static void ReleaseLockReference(Guid discountId, DiscountLockEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        var shouldDispose = false;
        lock (TableGuard)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 &&
                Locks.TryGetValue(discountId, out var current) &&
                ReferenceEquals(current, entry))
            {
                Locks.TryRemove(discountId, out _);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            entry.Semaphore.Dispose();
        }
    }
}
