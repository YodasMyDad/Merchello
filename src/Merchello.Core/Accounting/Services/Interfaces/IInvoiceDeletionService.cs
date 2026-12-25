using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Deletes invoices and says which ones were kept. The default <see cref="IInvoiceService"/> implements it.
/// </summary>
public interface IInvoiceDeletionService
{
    /// <summary>
    /// Soft-deletes invoices. One that still has the customer's money, or a payment link that cannot be closed, is kept.
    /// </summary>
    /// <param name="invoiceIds">The invoices to delete. Unknown and already deleted ones are left out of the result.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<InvoiceDeletionResult> DeleteInvoicesAsync(IEnumerable<Guid> invoiceIds, CancellationToken cancellationToken = default);
}
