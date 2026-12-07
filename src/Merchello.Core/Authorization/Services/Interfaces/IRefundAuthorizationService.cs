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
}
