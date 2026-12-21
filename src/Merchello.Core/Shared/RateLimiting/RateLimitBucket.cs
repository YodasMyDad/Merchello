namespace Merchello.Core.Shared.RateLimiting;

/// <summary>
/// Thread-safe rate limit bucket with lock-based synchronization and weighted sliding-window counting
/// (<c>prevCount * (1 - elapsedRatio) + currCount</c>) to eliminate fixed-window boundary burst amplification.
/// Uses a per-bucket lock to ensure correctness without global contention.
/// </summary>
internal sealed class RateLimitBucket
{
    private readonly object _lock = new();
    private int _previousCount;
    private int _currentCount;
    private DateTime _windowStart = DateTime.MinValue;
    private DateTime _expiry = DateTime.MinValue;
    private TimeSpan _window = TimeSpan.Zero;
    private bool _isExceeded;
    private bool _removed;

    public RateLimitBucket()
    {
    }

    public RateLimitBucket(DateTime now, TimeSpan window, int maxAttempts)
    {
        _window = window;
        _windowStart = now;
        _expiry = SafeAddWindow(now, window);
        if (1 <= maxAttempts)
        {
            _currentCount = 1;
            _isExceeded = _currentCount >= maxAttempts;
        }
        else
        {
            _currentCount = 0;
            _isExceeded = true;
        }
    }

    /// <summary>
    /// Atomically evaluates the weighted sliding-window count and increments the current window counter
    /// if the request is permitted. Returns false if this bucket has already been retired by cleanup.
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

            AdvanceWindowIfNeeded(now, window);

            var weightedPrevious = ComputeWeightedPreviousCount(now);
            var candidateWeighted = weightedPrevious + _currentCount + 1;

            if (candidateWeighted > maxAttempts)
            {
                _isExceeded = true;
                count = Math.Max(maxAttempts + 1, (int)Math.Ceiling(candidateWeighted));
                expiry = _expiry;
                return true;
            }

            _currentCount++;
            var effectiveCount = (int)Math.Floor(weightedPrevious) + _currentCount;
            _isExceeded = (weightedPrevious + _currentCount) >= maxAttempts;
            count = effectiveCount;
            expiry = _expiry;
            return true;
        }
    }

    /// <summary>
    /// Gets the current weighted sliding-window count if not expired.
    /// </summary>
    public int GetCount(DateTime now)
    {
        lock (_lock)
        {
            if (_removed)
            {
                return 0;
            }

            if (now < _expiry)
            {
                return (int)Math.Floor(ComputeWeightedPreviousCount(now)) + _currentCount;
            }

            if (_window > TimeSpan.Zero && _currentCount > 0)
            {
                var nextWindowExpiry = SafeAddWindow(_expiry, _window);
                if (now < nextWindowExpiry)
                {
                    var elapsedRatio = Math.Clamp((double)(now - _expiry).Ticks / _window.Ticks, 0.0, 1.0);
                    return (int)Math.Floor(_currentCount * (1.0 - elapsedRatio));
                }
            }

            return 0;
        }
    }

    /// <summary>
    /// Atomically marks this bucket as removed if both its active window and sliding-window carryover have expired.
    /// Prevents TOCTOU races where cleanup deletes a concurrently renewed bucket or drops active carryover state.
    /// </summary>
    public bool TryRetireIfExpired(DateTime now)
    {
        lock (_lock)
        {
            var fullExpiry = _currentCount > 0 && _window > TimeSpan.Zero
                ? SafeAddWindow(_expiry, _window)
                : _expiry;
            if (_removed || now < fullExpiry)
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

    private void AdvanceWindowIfNeeded(DateTime now, TimeSpan window)
    {
        if (now < _expiry)
        {
            return;
        }

        if (_window > TimeSpan.Zero && _expiry > DateTime.MinValue && window == _window)
        {
            var nextWindowExpiry = SafeAddWindow(_expiry, window);
            if (now < nextWindowExpiry)
            {
                _previousCount = _currentCount;
                _currentCount = 0;
                _windowStart = _expiry;
                _expiry = nextWindowExpiry;
                _isExceeded = false;
                return;
            }
        }

        _previousCount = 0;
        _currentCount = 0;
        _window = window;
        _windowStart = now;
        _expiry = SafeAddWindow(now, window);
        _isExceeded = false;
    }

    private double ComputeWeightedPreviousCount(DateTime now)
    {
        if (_previousCount <= 0 || _window <= TimeSpan.Zero || _windowStart == DateTime.MinValue)
        {
            return 0.0;
        }

        var elapsedTicks = (now - _windowStart).Ticks;
        var elapsedRatio = Math.Clamp((double)elapsedTicks / _window.Ticks, 0.0, 1.0);
        return _previousCount * (1.0 - elapsedRatio);
    }

    private static DateTime SafeAddWindow(DateTime timestamp, TimeSpan window) =>
        window <= TimeSpan.Zero || timestamp > DateTime.MaxValue - window
            ? timestamp
            : timestamp.Add(window);
}
