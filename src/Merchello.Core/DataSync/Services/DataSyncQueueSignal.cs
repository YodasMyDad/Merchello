using System.Collections.Concurrent;
using System.Threading.Channels;
using Merchello.Core.DataSync.Services.Interfaces;

namespace Merchello.Core.DataSync.Services;

public class DataSyncQueueSignal : IDataSyncQueueSignal
{
    private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = false,
        SingleWriter = false
    });

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeRuns = new();

    public void Signal(Guid runId) => _channel.Writer.TryWrite(runId);

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            if (await _channel.Reader.WaitToReadAsync(timeoutCts.Token))
            {
                while (_channel.Reader.TryRead(out _))
                {
                }

                return true;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return false;
    }

    public CancellationTokenSource RegisterActiveRun(Guid runId, CancellationToken hostStoppingToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(hostStoppingToken);
        _activeRuns[runId] = cts;
        return cts;
    }

    public void RequestCancel(Guid runId)
    {
        if (_activeRuns.TryGetValue(runId, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Run already completed
            }
        }
    }

    public void UnregisterActiveRun(Guid runId)
    {
        if (_activeRuns.TryRemove(runId, out var cts))
        {
            cts.Dispose();
        }
    }
}
