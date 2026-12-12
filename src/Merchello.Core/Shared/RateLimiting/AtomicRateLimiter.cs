using System.Collections.Concurrent;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;

namespace Merchello.Core.Shared.RateLimiting;

/// <summary>
/// Thread-safe rate limiter using ConcurrentDictionary with atomic operations.
/// Uses a sliding window approach with automatic cleanup of expired entries and bounded capacity.
/// </summary>
public class AtomicRateLimiter : IRateLimiter, IDisposable
{
    internal const int DefaultMaxBuckets = 50_000;
    internal const int DefaultMaxBucketsPerNamespace = 5_000;
    private const int MaxNamespaces = 256;
    private const string OverflowNamespace = "__overflow";

    private sealed class NamespacePartition
    {
        public ConcurrentDictionary<string, RateLimitBucket> Buckets { get; } = new(StringComparer.Ordinal);
        public int CleanupRunning;
    }

    private readonly int _maxBuckets;
    private readonly int _maxBucketsPerNamespace;
    private readonly ConcurrentDictionary<string, NamespacePartition> _partitions = new(StringComparer.Ordinal);
    private readonly Timer _cleanupTimer;
    private int _totalBuckets;
    private int _disposed;
    private int _cleanupRunning;

    /// <summary>
    /// Interval at which expired entries are cleaned up.
    /// </summary>
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);

    public AtomicRateLimiter()
        : this(DefaultMaxBuckets, DefaultMaxBucketsPerNamespace)
    {
    }

    internal AtomicRateLimiter(int maxBuckets, int maxBucketsPerNamespace)
    {
        _maxBuckets = Math.Max(1, maxBuckets);
        _maxBucketsPerNamespace = Math.Max(1, Math.Min(maxBucketsPerNamespace, _maxBuckets));

        // Start background cleanup timer without capturing ambient ExecutionContext
        using var suppressFlow = ExecutionContext.SuppressFlow();
        _cleanupTimer = new Timer(CleanupExpiredEntries, null, CleanupInterval, CleanupInterval);
    }

    /// <inheritdoc />
    public RateLimitResult TryAcquire(string key, int maxAttempts, TimeSpan window)
    {
        var now = DateTime.UtcNow;
        var partition = GetOrCreatePartition(key);

        // Loop handles the rare case where a bucket was retired by cleanup concurrently with lookup/insert.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (partition.Buckets.TryGetValue(key, out var existingBucket))
            {
                if (existingBucket.TryIncrementAndGet(now, window, maxAttempts, out var existingCount, out var existingExpiry))
                {
                    if (existingCount > maxAttempts)
                    {
                        var retryAfter = existingExpiry - now;
                        return RateLimitResult.RateLimited(existingCount, maxAttempts, retryAfter > TimeSpan.Zero ? retryAfter : null);
                    }

                    return RateLimitResult.Allowed(existingCount, maxAttempts);
                }

                if (partition.Buckets.TryRemove(new KeyValuePair<string, RateLimitBucket>(key, existingBucket)))
                {
                    Interlocked.Decrement(ref _totalBuckets);
                }

                continue;
            }

            if (partition.Buckets.Count >= _maxBucketsPerNamespace)
            {
                EnforceNamespaceCapacity(partition, now);
                if (partition.Buckets.Count >= _maxBucketsPerNamespace)
                {
                    return RateLimitResult.RateLimited(maxAttempts + 1, maxAttempts, TimeSpan.FromSeconds(1));
                }
            }

            if (Volatile.Read(ref _totalBuckets) >= _maxBuckets)
            {
                EnforceGlobalCapacity(now);
                if (Volatile.Read(ref _totalBuckets) >= _maxBuckets)
                {
                    return RateLimitResult.RateLimited(maxAttempts + 1, maxAttempts, TimeSpan.FromSeconds(1));
                }
            }

            var newBucket = new RateLimitBucket(now, window, maxAttempts);
            if (!partition.Buckets.TryAdd(key, newBucket))
            {
                continue;
            }

            Interlocked.Increment(ref _totalBuckets);

            if (1 > maxAttempts)
            {
                var retryAfter = window > TimeSpan.Zero ? window : (TimeSpan?)null;
                return RateLimitResult.RateLimited(1, maxAttempts, retryAfter);
            }

            return RateLimitResult.Allowed(1, maxAttempts);
        }

        // Fail closed when concurrent retirement retries are exhausted.
        return RateLimitResult.RateLimited(maxAttempts + 1, maxAttempts, TimeSpan.FromSeconds(1));
    }

    /// <inheritdoc />
    public int GetCurrentCount(string key)
    {
        if (TryGetPartition(key, out var partition) &&
            partition.Buckets.TryGetValue(key, out var bucket))
        {
            return bucket.GetCount(DateTime.UtcNow);
        }

        return 0;
    }

    /// <inheritdoc />
    public void Reset(string key)
    {
        if (TryGetPartition(key, out var partition) &&
            partition.Buckets.TryRemove(key, out var bucket))
        {
            Interlocked.Decrement(ref _totalBuckets);
            bucket.Retire();
        }
    }

    private NamespacePartition GetOrCreatePartition(string key)
    {
        var ns = ExtractNamespace(key);
        if (_partitions.TryGetValue(ns, out var existing))
        {
            return existing;
        }

        if (_partitions.Count >= MaxNamespaces)
        {
            return _partitions.GetOrAdd(OverflowNamespace, _ => new NamespacePartition());
        }

        return _partitions.GetOrAdd(ns, _ => new NamespacePartition());
    }

    private bool TryGetPartition(string key, out NamespacePartition partition)
    {
        var ns = ExtractNamespace(key);
        if (_partitions.TryGetValue(ns, out partition!))
        {
            return true;
        }

        return _partitions.TryGetValue(OverflowNamespace, out partition!);
    }

    private static string ExtractNamespace(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        var separatorIndex = key.IndexOf(':');
        return separatorIndex > 0 ? key[..separatorIndex] : string.Empty;
    }

    private void EnforceNamespaceCapacity(NamespacePartition partition, DateTime now)
    {
        if (Interlocked.CompareExchange(ref partition.CleanupRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            SweepExpiredPartition(partition, now);

            var target = _maxBucketsPerNamespace == 1 ? 0 : _maxBucketsPerNamespace * 9 / 10;
            var excess = partition.Buckets.Count - target;
            if (excess <= 0)
            {
                return;
            }

            EvictNonExceededFromPartition(partition, now, excess);
        }
        finally
        {
            Volatile.Write(ref partition.CleanupRunning, 0);
        }
    }

    private void EnforceGlobalCapacity(DateTime now)
    {
        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            SweepExpiredAll(now);

            var target = _maxBuckets == 1 ? 0 : _maxBuckets * 9 / 10;
            var excess = Volatile.Read(ref _totalBuckets) - target;
            if (excess <= 0)
            {
                return;
            }

            // Evict non-exceeded buckets starting from the largest namespaces so a noisy
            // namespace cannot evict buckets belonging to smaller security namespaces.
            var orderedPartitions = _partitions.Values
                .OrderByDescending(p => p.Buckets.Count)
                .ToList();

            var evicted = 0;
            foreach (var partition in orderedPartitions)
            {
                if (evicted >= excess)
                {
                    break;
                }

                evicted += EvictNonExceededFromPartition(partition, now, excess - evicted);
            }
        }
        finally
        {
            Volatile.Write(ref _cleanupRunning, 0);
        }
    }

    private int EvictNonExceededFromPartition(NamespacePartition partition, DateTime now, int countToEvict)
    {
        if (countToEvict <= 0)
        {
            return 0;
        }

        var candidates = new List<(KeyValuePair<string, RateLimitBucket> Entry, DateTime Expiry)>();
        foreach (var kvp in partition.Buckets)
        {
            var (expiry, isExceeded) = kvp.Value.GetEvictionSnapshot(now);
            if (!isExceeded)
            {
                candidates.Add((kvp, expiry));
            }
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        candidates.Sort((a, b) => a.Expiry.CompareTo(b.Expiry));

        var evicted = 0;
        foreach (var (entry, _) in candidates)
        {
            if (evicted >= countToEvict)
            {
                break;
            }

            if (entry.Value.TryRetireIfNotExceeded(now) && partition.Buckets.TryRemove(entry))
            {
                Interlocked.Decrement(ref _totalBuckets);
                evicted++;
            }
        }

        return evicted;
    }

    private void CleanupExpiredEntries(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            SweepExpiredAll(DateTime.UtcNow);
        }
        finally
        {
            Volatile.Write(ref _cleanupRunning, 0);
        }
    }

    private void SweepExpiredAll(DateTime now)
    {
        foreach (var kvp in _partitions)
        {
            SweepExpiredPartition(kvp.Value, now);
        }
    }

    private void SweepExpiredPartition(NamespacePartition partition, DateTime now)
    {
        foreach (var kvp in partition.Buckets)
        {
            if (kvp.Value.TryRetireIfExpired(now) && partition.Buckets.TryRemove(kvp))
            {
                Interlocked.Decrement(ref _totalBuckets);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cleanupTimer.Dispose();
        _partitions.Clear();
        Volatile.Write(ref _totalBuckets, 0);
    }
}
