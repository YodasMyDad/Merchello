namespace Merchello.Core.Fulfilment.Services.Interfaces;

/// <summary>
/// Lightweight coalesced signal used to wake <see cref="FulfilmentRetryJob"/> promptly when a disabled
/// fulfilment provider is re-enabled, so paid orders held back while it was disabled submit without waiting
/// for the next polling interval.
/// </summary>
public interface IFulfilmentRetryTrigger
{
    void SignalProviderEnabled();

    Task<bool> WaitForSignalAsync(TimeSpan timeout, CancellationToken ct);
}
