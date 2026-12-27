using System.Threading.Channels;
using Merchello.Core.Fulfilment.Services.Interfaces;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Bounded single-slot coalescing channel so bursts of provider enable changes wake <see cref="FulfilmentRetryJob"/> once.
/// </summary>
public sealed class FulfilmentRetryTrigger : IFulfilmentRetryTrigger
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });

    public void SignalProviderEnabled()
    {
        _channel.Writer.TryWrite(true);
    }

    public async Task<bool> WaitForSignalAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            while (await _channel.Reader.WaitToReadAsync(timeoutCts.Token))
            {
                if (_channel.Reader.TryRead(out _))
                {
                    return true;
                }
            }

            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
