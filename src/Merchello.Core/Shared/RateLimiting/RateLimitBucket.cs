namespace Merchello.Core.Shared.RateLimiting;

/// <summary>
/// Thread-safe rate limit bucket with lock-based synchronization.
/// Uses a per-bucket lock to ensure correctness without global contention.
/// </summary>
internal sealed class RateLimitBucket
{
    private readonly object _lock = new();
    private int _count;
    private DateTime _expiry = DateTime.MinValue;
    private bool _isExceeded;
    private bool _removed;

    public RateLimitBucket()
    {
    }

    public RateLimitBucket(DateTime now, TimeSpan window, int maxAttempts)
    {
        _count = 1;
        _expiry = now.Add(window);
        _isExceeded = _count >= maxAttempts;
    }

    /// <summary>
    /// Atomically increments the counter, resetting if the window has expired.
    /// Returns false if this bucket has already been retired by cleanup.
    /// </summary>
    public bool TryIncrementAndGet(DateTime now, TimeSpan window, int maxAttempts, out int count, out DateTime expiry)
    {
        lock (_lock)
        {
            if (_removed)
            {
                count = 0;
                expiry = DateTime.MinValue;
                return false;
            }

            if (now >= _expiry)
            {
                _count = 1;
                _expiry = now.Add(window);
            }
            else
            {
                _count++;
            }

            _isExceeded = _count >= maxAttempts;
            count = _count;
            expiry = _expiry;
            return true;
        }
    }

    /// <summary>
    /// Gets the current count if not expired.
    /// </summary>
    public int GetCount(DateTime now)
    {
        lock (_lock)
        {
            return _removed || now >= _expiry ? 0 : _count;
        }
    }

    /// <summary>
    /// Atomically marks this bucket as removed if it is currently expired.
    /// Prevents TOCTOU races where cleanup deletes a concurrently renewed bucket.
    /// </summary>
    public bool TryRetireIfExpired(DateTime now)
    {
        lock (_lock)
        {
            if (_removed || now < _expiry)
            {
                return false;
            }

            _removed = true;
            return true;
        }
    }

    /// <summary>
    /// Atomically marks this bucket as removed only if it is NOT an active rate-limited/exhausted lockout.
    /// Prevents capacity eviction from ever clearing active security lockouts.
    /// </summary>
    public bool TryRetireIfNotExceeded(DateTime now)
    {
        lock (_lock)
        {
            if (_removed || (now < _expiry && _isExceeded))
            {
                return false;
            }

            _removed = true;
            return true;
        }
    }

    /// <summary>
    /// Unconditionally marks this bucket as removed (used for explicit reset).
    /// </summary>
    public void Retire()
    {
        lock (_lock)
        {
            _removed = true;
        }
    }

    /// <summary>
    /// Gets an atomic snapshot of expiry and whether this bucket is an active lockout.
    /// </summary>
    public (DateTime Expiry, bool IsExceeded) GetEvictionSnapshot(DateTime now)
    {
        lock (_lock)
        {
            return (_expiry, !_removed && now < _expiry && _isExceeded);
        }
    }

    /// <summary>
    /// Gets the current expiry timestamp safely.
    /// </summary>
    public DateTime GetExpiry()
    {
        lock (_lock)
        {
            return _expiry;
        }
    }
}
