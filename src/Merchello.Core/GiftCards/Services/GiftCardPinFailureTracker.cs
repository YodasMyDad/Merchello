using System.Collections.Concurrent;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Bounded, thread-safe per-gift-card failed PIN attempt tracker used to prevent brute-forcing
/// gift card PINs across IPs or endpoints without introducing an unbounded memory map.
/// </summary>
internal sealed class GiftCardPinFailureTracker
{
    public const int DefaultMaxFailedAttempts = 5;
    public static readonly TimeSpan DefaultLockoutWindow = TimeSpan.FromMinutes(15);
    private const int DefaultMaxTrackedCards = 10_000;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, FailureEntry> _entries = new();
    private readonly int _maxFailedAttempts;
    private readonly TimeSpan _lockoutWindow;
    private readonly int _maxTrackedCards;
    private int _cleanupRunning;
    private long _lastPruneTicks;

    private sealed class FailureEntry
    {
        public readonly object SyncRoot = new();
        public int FailedAttempts;
        public DateTime WindowExpiresUtc;
        public bool Removed;
    }

    public GiftCardPinFailureTracker(
        int maxFailedAttempts = DefaultMaxFailedAttempts,
        TimeSpan? lockoutWindow = null,
        int maxTrackedCards = DefaultMaxTrackedCards)
    {
        _maxFailedAttempts = maxFailedAttempts;
        _lockoutWindow = lockoutWindow ?? DefaultLockoutWindow;
        _maxTrackedCards = maxTrackedCards;
        _lastPruneTicks = DateTime.UtcNow.Ticks;
    }

    internal int TrackedCardCount => _entries.Count;

    public bool IsLockedOut(Guid giftCardId, DateTime utcNow)
    {
        if (!_entries.TryGetValue(giftCardId, out var entry))
        {
            return false;
        }

        var expired = false;
        bool lockedOut;
        lock (entry.SyncRoot)
        {
            if (entry.Removed || entry.FailedAttempts == 0)
            {
                return false;
            }

            if (utcNow >= entry.WindowExpiresUtc)
            {
                entry.Removed = true;
                expired = true;
                lockedOut = false;
            }
            else
            {
                lockedOut = entry.FailedAttempts >= _maxFailedAttempts;
            }
        }

        if (expired)
        {
            _entries.TryRemove(new KeyValuePair<Guid, FailureEntry>(giftCardId, entry));
        }

        return lockedOut;
    }

    public int RecordFailure(Guid giftCardId, DateTime utcNow)
    {
        MaybePruneOrEvict(utcNow);

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var entry = _entries.GetOrAdd(giftCardId, static _ => new FailureEntry());
            lock (entry.SyncRoot)
            {
                if (entry.Removed)
                {
                    _entries.TryRemove(new KeyValuePair<Guid, FailureEntry>(giftCardId, entry));
                    continue;
                }

                if (entry.FailedAttempts == 0 || utcNow >= entry.WindowExpiresUtc)
                {
                    entry.FailedAttempts = 1;
                    entry.WindowExpiresUtc = utcNow.Add(_lockoutWindow);
                }
                else
                {
                    entry.FailedAttempts++;
                    if (entry.FailedAttempts >= _maxFailedAttempts)
                    {
                        // Enforce full lockout duration from the attempt that tripped the threshold
                        entry.WindowExpiresUtc = utcNow.Add(_lockoutWindow);
                    }
                }

                return entry.FailedAttempts;
            }
        }

        return 1;
    }

    public void Reset(Guid giftCardId)
    {
        if (_entries.TryRemove(giftCardId, out var entry))
        {
            lock (entry.SyncRoot)
            {
                entry.Removed = true;
            }
        }
    }

    public void Clear()
    {
        foreach (var kvp in _entries)
        {
            if (_entries.TryRemove(kvp))
            {
                lock (kvp.Value.SyncRoot)
                {
                    kvp.Value.Removed = true;
                }
            }
        }
    }

    private void MaybePruneOrEvict(DateTime utcNow)
    {
        var overCapacity = _entries.Count >= _maxTrackedCards;
        var lastTicks = Volatile.Read(ref _lastPruneTicks);
        var pruneDue = utcNow.Ticks - lastTicks >= PruneInterval.Ticks;
        if (!overCapacity && !pruneDue)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Volatile.Write(ref _lastPruneTicks, utcNow.Ticks);

            foreach (var kvp in _entries)
            {
                var expired = false;
                lock (kvp.Value.SyncRoot)
                {
                    if (!kvp.Value.Removed && kvp.Value.FailedAttempts > 0 && utcNow >= kvp.Value.WindowExpiresUtc)
                    {
                        kvp.Value.Removed = true;
                        expired = true;
                    }
                }

                if (expired)
                {
                    _entries.TryRemove(kvp);
                }
            }

            var targetCount = Math.Max(1, _maxTrackedCards * 9 / 10);
            var excess = _entries.Count - targetCount;
            if (excess <= 0)
            {
                return;
            }

            var toEvict = _entries
                .Select(kvp =>
                {
                    DateTime expires;
                    lock (kvp.Value.SyncRoot)
                    {
                        expires = kvp.Value.WindowExpiresUtc;
                    }

                    return (Kvp: kvp, ExpiresUtc: expires);
                })
                .OrderBy(x => x.ExpiresUtc)
                .Take(excess)
                .ToList();

            foreach (var item in toEvict)
            {
                if (_entries.TryRemove(item.Kvp))
                {
                    lock (item.Kvp.Value.SyncRoot)
                    {
                        item.Kvp.Value.Removed = true;
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _cleanupRunning, 0);
        }
    }
}
