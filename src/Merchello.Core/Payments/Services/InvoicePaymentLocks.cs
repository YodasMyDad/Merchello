namespace Merchello.Core.Payments.Services;

/// <summary>
/// Shared striped per-invoice semaphores that serialize concurrent standard and vaulted
/// payment attempts against the same invoice.
/// </summary>
internal static class InvoicePaymentLocks
{
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static SemaphoreSlim GetLock(Guid invoiceId) =>
        Locks[(invoiceId.GetHashCode() & int.MaxValue) % Locks.Length];
}
