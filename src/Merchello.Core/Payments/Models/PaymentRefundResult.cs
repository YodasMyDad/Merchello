using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Payments.Models;

/// <summary>
/// What <c>IPaymentService.ProcessRefundAsync</c> returns: a <see cref="CrudResult{T}"/> that also says when nobody
/// knows whether the money went back.
/// </summary>
public class PaymentRefundResult : CrudResult<Payment>
{
    /// <summary>
    /// The refund was sent, or is being sent, and the gateway gave no answer that proves it was refused. Treat it as
    /// refunded until someone has checked, and repeat it only with the same idempotency key. Always false on success.
    /// </summary>
    public bool IsOutcomeUnknown { get; set; }
}
