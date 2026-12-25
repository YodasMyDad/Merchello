namespace Merchello.Core.Shared.Locking;

/// <summary>
/// Another request kept the same order, basket or draft busy for too long. Nothing was changed, so the call can be made again.
/// </summary>
public sealed class LockBusyException() : TimeoutException(
    "This order is being changed by another request. Nothing was saved. Please try again in a moment.");
