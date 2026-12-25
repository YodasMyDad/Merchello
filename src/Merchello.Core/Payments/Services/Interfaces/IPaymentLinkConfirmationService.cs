using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Payments.Services.Interfaces;

/// <summary>
/// What staff can confirm when Merchello cannot find it out itself. The default <see cref="IPaymentLinkService"/> implements it.
/// </summary>
public interface IPaymentLinkConfirmationService
{
    /// <summary>
    /// Lets an order be paid again although an earlier payment was never confirmed. Refused when the payment is not old
    /// enough, or is no longer the one that the person was shown.
    /// </summary>
    Task<CrudResult<bool>> AllowAnotherPaymentAsync(AllowAnotherPaymentParameters parameters, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets a link that Merchello could not close, because the person has closed it at the gateway.
    /// </summary>
    Task<CrudResult<bool>> ConfirmPaymentLinkClosedAsync(ConfirmPaymentLinkClosedParameters parameters, CancellationToken cancellationToken = default);
}
