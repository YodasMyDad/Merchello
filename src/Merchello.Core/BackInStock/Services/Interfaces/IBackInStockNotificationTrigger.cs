namespace Merchello.Core.BackInStock.Services.Interfaces;

/// <summary>
/// Lightweight coalesced signal used to wake <see cref="BackInStockNotificationJob"/> promptly
/// after inventory stock increases or reservations are released, while keeping dispatch batched.
/// </summary>
public interface IBackInStockNotificationTrigger
{
    void SignalRestockDetected();

    Task<bool> WaitForSignalAsync(TimeSpan timeout, CancellationToken ct);
}
