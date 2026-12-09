using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Tax.Providers.Interfaces;

/// <summary>
/// Optional companion interface for tax providers that support post-calculation transaction
/// lifecycle operations (commit/record on payment, void on cancellation, refund/reversal on refund).
/// </summary>
public interface ITaxTransactionLifecycleProvider
{
    /// <summary>
    /// Commits or records a tax transaction with the external provider once payment is settled.
    /// </summary>
    Task<TaxTransactionLifecycleResult> CommitTransactionAsync(
        TaxTransactionCommitRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Voids or deletes a previously created/recorded tax transaction when an invoice is cancelled.
    /// </summary>
    Task<TaxTransactionLifecycleResult> VoidTransactionAsync(
        TaxTransactionVoidRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a full or partial refund/reversal against an existing tax transaction.
    /// </summary>
    Task<TaxTransactionLifecycleResult> RefundTransactionAsync(
        TaxTransactionRefundRequest request,
        CancellationToken cancellationToken = default);
}
