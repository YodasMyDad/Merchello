using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Parameters;

namespace Merchello.Core.Authorization.Services.Interfaces;

/// <summary>
/// Evaluates refund requests against the current backoffice user's effective store-currency refund cap.
/// </summary>
public interface IRefundAuthorizationService
{
    /// <summary>
    /// Authorizes a refund request against the user's refund capability and configured store-currency cap.
    /// </summary>
    Task<RefundAuthorizationDecision> AuthorizeRefundAsync(
        AuthorizeRefundParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Authorizes an invoice-level refund, store credit, or exchange difference settlement against the
    /// user's refund capability and cumulative per-invoice store-currency cap (counting both payment refunds
    /// and settled store-credit returns).
    /// </summary>
    Task<RefundAuthorizationDecision> AuthorizeInvoiceSettlementAsync(
        AuthorizeInvoiceSettlementParameters parameters,
        CancellationToken ct = default)
        => throw new NotSupportedException("Invoice-level settlement authorization is not implemented by this provider.");
}
