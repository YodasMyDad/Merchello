namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Expires stale unpaid checkout ghost invoices and releases their held inventory reservations.
/// </summary>
public interface IUnpaidInvoiceExpirationService
{
    /// <summary>
    /// Cancels unpaid checkout invoices older than <paramref name="maxAge"/> that have no recorded
    /// payments, no purchase order number, and unpublished deferred notifications, releasing any
    /// tracked inventory reservations held by their orders.
    /// </summary>
    /// <returns>The number of expired invoices cancelled.</returns>
    Task<int> ExpireUnpaidCheckoutInvoicesAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken = default);
}
