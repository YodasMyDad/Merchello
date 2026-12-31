namespace Merchello.Core.Shared.Locking;

/// <summary>
/// Work that waits for the release of a lock. It then runs in the order in which it came, each piece in the context
/// (store, request) in which it was added.
/// </summary>
internal sealed class HeldBackWork
{
    private readonly Lock _lock = new();
    private readonly List<(ExecutionContext? Context, Func<Task> Work)> _items = [];
    private bool _isClosed;

    /// <summary>False when the lock is released already.</summary>
    public bool TryAdd(Func<Task> work)
    {
        lock (_lock)
        {
            if (_isClosed)
            {
                return false;
            }

            _items.Add((ExecutionContext.Capture(), work));
            return true;
        }
    }

    /// <summary>
    /// Call after the release. Work that is added by this work does not wait: no lock is held any more.
    /// </summary>
    public async Task RunAsync()
    {
        lock (_lock)
        {
            _isClosed = true;
        }

        foreach (var (context, work) in _items)
        {
            try
            {
                await StartIn(context, work);
            }
            catch
            {
                // The work logs its own failures. What failed here must not stop the rest, or hide an error of the caller.
            }
        }
    }

    private static Task StartIn(ExecutionContext? context, Func<Task> work)
    {
        if (context == null)
        {
            return work();
        }

        var started = Task.CompletedTask;
        ExecutionContext.Run(context, _ => started = work(), null);
        return started;
    }
}
