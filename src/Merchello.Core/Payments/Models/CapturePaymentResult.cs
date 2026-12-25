using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Payments.Models;

/// <summary>
/// What <c>IPaymentService.CapturePaymentAsync</c> returns: a <see cref="CrudResult{T}"/> that also says when nobody
/// knows whether the money was taken.
/// </summary>
public class CapturePaymentResult : CrudResult<Payment>
{
    /// <summary>
    /// The capture was sent and failed, and Merchello cannot ask this gateway whether the money was taken after all. Do not
    /// repeat it before someone has checked. Always false on success.
    /// </summary>
    public bool IsOutcomeUnknown { get; set; }
}
