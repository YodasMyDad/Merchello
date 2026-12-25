using Microsoft.Extensions.Logging;

namespace Merchello.Core.Shared.Locking;

/// <summary>
/// Lets one request at a time work on the same order, basket, draft or customer. It only covers this server; row locks in
/// the database cover the others. A request may take a lock again that it already has.
/// Order: customer credit, basket, draft order, shipment, invoice.
/// </summary>
/// <param name="stripes">How many keys can be locked at the same time. Keys that share a stripe wait for each other.</param>
/// <param name="holdsBackNotifications">
/// Notifications about what is saved are handled after the lock is released, because a handler may need any other lock.
/// False for the locks that come first in the order: the handlers may run inside those.
/// </param>
/// <param name="nestedLimit">Another limit than <see cref="DefaultNestedLimit"/>, for tests.</param>
/// <param name="followUpLimit">Another limit than <see cref="FollowUpLimit"/>, for tests.</param>
internal sealed class RequestLock(
    int stripes,
    bool holdsBackNotifications,
    TimeSpan? nestedLimit = null,
    TimeSpan? followUpLimit = null)
{
    /// <summary>
    /// How long a request that already has a lock waits for the next one. Requests that wait for each other end here.
    /// Well below the 90 seconds after which the checkout page stops waiting, so the shopper still gets the answer.
    /// </summary>
    internal static readonly TimeSpan DefaultNestedLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The limit for work that follows on something that has happened already: see <see cref="StartFollowUp"/>. Longer than
    /// a payment waits for its gateway (75 seconds).
    /// </summary>
    internal static readonly TimeSpan FollowUpLimit = TimeSpan.FromSeconds(90);

    private static readonly AsyncLocal<bool> IsFollowUp = new();

    private readonly TimeSpan _nestedLimit = nestedLimit ?? DefaultNestedLimit;
    private readonly TimeSpan _followUpLimit = followUpLimit ?? FollowUpLimit;

    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, stripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Call first in an async method that must not be given up because a slow payment keeps a lock busy: handlers of what
    /// is saved, and giving money back. It counts for everything that this method calls.
    /// </summary>
    public static void StartFollowUp() => IsFollowUp.Value = true;

    /// <param name="key">What to lock. Nothing is locked for an empty ID.</param>
    /// <param name="action">The work.</param>
    /// <param name="goOnWhenBusy">
    /// Give a logger only where a row lock in the database protects the same data: after the limit the work
    /// then goes on with that lock alone. Without it a <see cref="LockBusyException"/> is thrown, before any work is done.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<T> ExecuteAsync<T>(
        Guid key,
        Func<Task<T>> action,
        CancellationToken cancellationToken,
        ILogger? goOnWhenBusy = null)
    {
        var stripe = _stripes[GetIndex(key)];
        if (key == Guid.Empty || HeldLock.IsHeld(stripe))
        {
            return await action();
        }

        var isTaken = await WaitAsync(stripe, goOnWhenBusy, cancellationToken);
        var held = HeldLock.Enter(stripe, isTaken, holdsBackNotifications);
        try
        {
            return await action();
        }
        finally
        {
            await held.ReleaseAsync();
        }
    }

    public Task ExecuteAsync(Guid key, Func<Task> action, CancellationToken cancellationToken, ILogger? goOnWhenBusy = null) =>
        ExecuteAsync(
            key,
            async () =>
            {
                await action();
                return true;
            },
            cancellationToken,
            goOnWhenBusy);

    /// <summary>
    /// Locks several keys, always in the same order.
    /// </summary>
    public Task ExecuteAllAsync(IEnumerable<Guid> keys, Func<Task> action, CancellationToken cancellationToken)
    {
        var next = keys
            .Where(key => key != Guid.Empty)
            .DistinctBy(GetIndex)
            .OrderByDescending(GetIndex)
            .Aggregate(action, (inner, key) => () => ExecuteAsync(key, inner, cancellationToken));
        return next();
    }

    internal SemaphoreSlim GetStripe(Guid key) => _stripes[GetIndex(key)];

    internal IReadOnlyList<SemaphoreSlim> Stripes => _stripes;

    private int GetIndex(Guid key) => (key.GetHashCode() & int.MaxValue) % _stripes.Length;

    private async Task<bool> WaitAsync(SemaphoreSlim stripe, ILogger? goOnWhenBusy, CancellationToken cancellationToken)
    {
        if (!HeldLock.IsAnyHeld)
        {
            await stripe.WaitAsync(cancellationToken);
            return true;
        }

        var limit = IsFollowUp.Value ? _followUpLimit : _nestedLimit;
        if (await stripe.WaitAsync(limit, cancellationToken))
        {
            return true;
        }

        if (goOnWhenBusy == null)
        {
            throw new LockBusyException();
        }

        goOnWhenBusy.LogWarning(
            "Another request has kept this order busy for {Seconds} seconds, and this one keeps a different order busy. They may be waiting for each other, so this one goes on with the database lock only.",
            limit.TotalSeconds);
        return false;
    }
}
