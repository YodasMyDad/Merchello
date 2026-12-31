using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Collects the deliveries stored while a notification is handled, and sends them once every handler has run.
/// All rows are therefore stored before the first wait, and one slow server cannot hold up the other handlers.
/// </summary>
internal sealed class InlineDeliveryQueue : IDisposable
{
    private const int MaxConcurrentWebhooks = 5;

    private static readonly AsyncLocal<InlineDeliveryQueue?> Ambient = new();
    private static readonly OutboundDeliveryType[] SendOrder =
        [OutboundDeliveryType.Email, OutboundDeliveryType.Webhook, OutboundDeliveryType.UcpWebhook];

    private readonly Lock _lock = new();
    private readonly List<InlineDelivery> _deliveries = [];
    private bool _isClosed;

    private InlineDeliveryQueue()
    {
    }

    /// <summary>
    /// Opens a queue for the current notification. Returns null when an outer notification already has one.
    /// </summary>
    public static InlineDeliveryQueue? OpenUnlessNested()
    {
        if (Ambient.Value is { _isClosed: false })
        {
            return null;
        }

        return Ambient.Value = new InlineDeliveryQueue();
    }

    /// <summary>
    /// Sends the deliveries now, within the limit, unless a notification is being handled: then they are sent when it ends.
    /// </summary>
    public static async Task SendOrDeferAsync(
        IReadOnlyList<InlineDelivery> deliveries,
        InlineDeliveryBudget budget,
        CancellationToken ct)
    {
        if (Ambient.Value?.TryAdd(deliveries) != true)
        {
            await SendAsync(deliveries, budget, ct);
        }
    }

    /// <summary>
    /// Closes the queue and sends what it holds, within the limit.
    /// </summary>
    public Task CloseAndSendAsync(InlineDeliveryBudget budget, CancellationToken ct)
    {
        Dispose();
        return SendAsync(_deliveries, budget, ct);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _isClosed = true;
        }

        if (Ambient.Value == this)
        {
            Ambient.Value = null;
        }
    }

    private bool TryAdd(IReadOnlyList<InlineDelivery> deliveries)
    {
        lock (_lock)
        {
            if (_isClosed)
            {
                return false;
            }

            _deliveries.AddRange(deliveries);
            return true;
        }
    }

    private static async Task SendAsync(IReadOnlyList<InlineDelivery> deliveries, InlineDeliveryBudget budget, CancellationToken ct)
    {
        foreach (var type in SendOrder)
        {
            var waiting = new Queue<InlineDelivery>(deliveries.Where(d => d.Type == type));
            var maxConcurrent = type == OutboundDeliveryType.Webhook ? MaxConcurrentWebhooks : 1;
            List<Task> running = [];

            while (waiting.Count > 0 || running.Count > 0)
            {
                while (waiting.Count > 0 && running.Count < maxConcurrent && !budget.IsSpent && !ct.IsCancellationRequested)
                {
                    running.Add(waiting.Dequeue().Start());
                }

                // Anything not started stays stored as Pending for the background job. Anything started runs on by itself.
                if (running.Count == 0 || !await budget.WaitAsync(Task.WhenAny(running), ct))
                {
                    return;
                }

                running.RemoveAll(t => t.IsCompleted);
            }
        }
    }
}
