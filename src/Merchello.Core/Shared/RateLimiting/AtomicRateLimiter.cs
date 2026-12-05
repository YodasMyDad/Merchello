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
    private const int MaxBuckets = 50_000;
    private readonly ConcurrentDictionary<string, RateLimitBucket> _buckets = new();
    private readonly Timer _cleanupTimer;
    private int _disposed;
    private int _cleanupRunning;

    /// <summary>
    /// Interval at which expired entries are cleaned up.
    /// </summary>
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);

    public AtomicRateLimiter()
    {
        // Start background cleanup timer without capturing ambient ExecutionContext
        using var suppressFlow = ExecutionContext.SuppressFlow();
        _cleanupTimer = new Timer(CleanupExpiredEntries, null, CleanupInterval, CleanupInterval);
    }

    /// <inheritdoc />
    public RateLimitResult TryAcquire(string key, int maxAttempts, TimeSpan window)
    {
        var now = DateTime.UtcNow;

        if (_buckets.Count >= MaxBuckets)
        {
            EnforceCapacity(now);
        }

        // Loop handles the rare case where a bucket was retired by cleanup concurrently with GetOrAdd.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var bucket = _buckets.GetOrAdd(key, _ => new RateLimitBucket());

            if (bucket.TryIncrementAndGet(now, window, out var count, out var expiry))
            {
                if (count > maxAttempts)
                {
                    var retryAfter = expiry - now;
                    return RateLimitResult.RateLimited(count, maxAttempts, retryAfter > TimeSpan.Zero ? retryAfter : null);
                }

                return RateLimitResult.Allowed(count, maxAttempts);
            }

            // Bucket was retired concurrently; ensure it is removed before retrying.
            _buckets.TryRemove(new KeyValuePair<string, RateLimitBucket>(key, bucket));
        }

        return RateLimitResult.Allowed(1, maxAttempts);
    }

    /// <inheritdoc />
    public int GetCurrentCount(string key)
    {
        if (_buckets.TryGetValue(key, out var bucket))
        {
            return bucket.GetCount(DateTime.UtcNow);
        }
        return 0;
    }

    /// <inheritdoc />
    public void Reset(string key)
    {
        if (_buckets.TryRemove(key, out var bucket))
        {
            bucket.Retire();
        }
    }

    private void EnforceCapacity(DateTime now)
    {
        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            SweepExpired(now);

            var excess = _buckets.Count - (MaxBuckets * 9 / 10);
            if (excess <= 0)
            {
                return;
            }

            var toEvict = _buckets
                .OrderBy(kvp => kvp.Value.GetExpiry())
                .Take(excess)
                .ToList();

            foreach (var kvp in toEvict)
            {
                if (_buckets.TryRemove(kvp))
                {
                    kvp.Value.Retire();
                }
            }
        }
        finally
        {
            Volatile.Write(ref _cleanupRunning, 0);
        }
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
            SweepExpired(DateTime.UtcNow);
        }
        finally
        {
            Volatile.Write(ref _cleanupRunning, 0);
        }
    }

    private void SweepExpired(DateTime now)
    {
        foreach (var kvp in _buckets)
        {
            if (kvp.Value.TryRetireIfExpired(now))
            {
                _buckets.TryRemove(kvp);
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
        _buckets.Clear();
    }
}
