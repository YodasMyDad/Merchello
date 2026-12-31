using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// How long one request (or one notification, outside a request) may wait in total for emails and webhooks to be sent,
/// however many there are. Only waiting time counts. What does not fit is sent by <see cref="OutboundDeliveryJob"/>.
/// </summary>
internal sealed class InlineDeliveryBudget(TimeSpan limit)
{
    internal static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(5);

    internal static readonly object RequestItemKey = new();
    private long _waitedTicks;

    public bool IsSpent => Remaining <= TimeSpan.Zero;

    private TimeSpan Remaining => limit - TimeSpan.FromTicks(Interlocked.Read(ref _waitedTicks));

    /// <summary>
    /// Returns the limit shared by everything the current request sends, or a new one when there is no request.
    /// </summary>
    public static InlineDeliveryBudget ForCurrentRequest(IHttpContextAccessor? httpContextAccessor, TimeSpan? limit = null)
    {
        var items = httpContextAccessor?.HttpContext?.Items;
        if (items == null)
        {
            return new InlineDeliveryBudget(limit ?? DefaultLimit);
        }

        if (items.TryGetValue(RequestItemKey, out var existing) && existing is InlineDeliveryBudget shared)
        {
            return shared;
        }

        var created = new InlineDeliveryBudget(limit ?? DefaultLimit);
        items[RequestItemKey] = created;
        return created;
    }

    /// <summary>
    /// Waits for <paramref name="task"/> until it ends, the limit is reached or the caller gives up.
    /// The task itself is never cancelled, so a message that is already on its way is not sent again.
    /// </summary>
    /// <returns>True when the task has ended.</returns>
    public async Task<bool> WaitAsync(Task task, CancellationToken ct)
    {
        var remaining = Remaining;
        if (task.IsCompleted || remaining <= TimeSpan.Zero || ct.IsCancellationRequested)
        {
            return task.IsCompleted;
        }

        var started = Stopwatch.GetTimestamp();
        using var stopTimer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timer = Task.Delay(remaining, stopTimer.Token);
        var hasTimedOut = await Task.WhenAny(task, timer) == timer && !ct.IsCancellationRequested;
        await stopTimer.CancelAsync();

        // A timer can fire a little early. The limit is used up all the same.
        var waited = Stopwatch.GetElapsedTime(started);
        Interlocked.Add(ref _waitedTicks, (hasTimedOut && waited < remaining ? remaining : waited).Ticks);

        return task.IsCompleted;
    }
}
