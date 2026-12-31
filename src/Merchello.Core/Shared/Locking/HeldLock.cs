namespace Merchello.Core.Shared.Locking;

/// <summary>
/// A lock that the current request has. It follows the async flow, so work that the request starts can see it as well.
/// Work that goes on after the release, such as a Task.Run nobody waits for, sees that it is released.
/// </summary>
internal sealed class HeldLock
{
    private static readonly AsyncLocal<HeldLock?> Innermost = new();

    private readonly SemaphoreSlim _stripe;
    private readonly bool _isTaken;
    private readonly HeldLock? _outer;
    private readonly HeldBackWork? _heldBack;
    private volatile bool _isReleased;

    private HeldLock(SemaphoreSlim stripe, bool isTaken, HeldLock? outer, HeldBackWork? heldBack)
    {
        _stripe = stripe;
        _isTaken = isTaken;
        _outer = outer;
        _heldBack = heldBack;
    }

    public static bool IsAnyHeld => Find(_ => true) != null;

    public static bool IsHeld(SemaphoreSlim stripe) => Find(held => held._stripe == stripe) != null;

    /// <summary>
    /// Keeps the work until the outermost lock that holds back notifications is released. False when there is none: the
    /// caller then does the work itself, now.
    /// </summary>
    public static bool TryHoldBack(Func<Task> work) => Find(held => held._heldBack != null)?._heldBack!.TryAdd(work) == true;

    /// <summary>
    /// Call directly in the method that also calls <see cref="ReleaseAsync"/>: what it sets is seen there and further down.
    /// </summary>
    public static HeldLock Enter(SemaphoreSlim stripe, bool isTaken, bool holdsBackNotifications)
    {
        var isFirst = holdsBackNotifications && Find(held => held._heldBack != null) == null;
        return Innermost.Value = new HeldLock(stripe, isTaken, Innermost.Value, isFirst ? new HeldBackWork() : null);
    }

    /// <summary>
    /// Releases the lock and then does what was held back. A failure of that work is never thrown.
    /// </summary>
    public Task ReleaseAsync()
    {
        _isReleased = true;
        Innermost.Value = _outer;
        if (_isTaken)
        {
            _stripe.Release();
        }

        return _heldBack?.RunAsync() ?? Task.CompletedTask;
    }

    private static HeldLock? Find(Func<HeldLock, bool> isMatch)
    {
        var held = Innermost.Value;
        while (held != null && (held._isReleased || !isMatch(held)))
        {
            held = held._outer;
        }

        return held;
    }
}
