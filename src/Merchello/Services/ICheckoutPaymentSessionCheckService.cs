using Merchello.Core.Payments.Dtos;

namespace Merchello.Services;

/// <summary>
/// Checks a payment session just before it is charged. Companion to
/// <see cref="ICheckoutPaymentsOrchestrationService"/>, implemented by the same service, so custom implementations
/// keep compiling.
/// </summary>
public interface ICheckoutPaymentSessionCheckService
{
    /// <summary>
    /// Checks that the session's invoice is still the one this checkout would charge, for the same amount.
    /// </summary>
    Task<CheckPaymentSessionResultDto> CheckPaymentSessionAsync(
        CheckPaymentSessionDto request,
        CancellationToken ct = default);

    /// <summary>
    /// Whether an earlier payment stops the current basket from being paid, and whether the shopper may pay another way.
    /// </summary>
    /// <param name="invoiceId">The invoice, when it is paid by its own ID instead of from the basket.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<PaymentHoldDto> GetPaymentHoldAsync(Guid? invoiceId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lets the shopper pay another way after an earlier payment was never confirmed. Does nothing before that is allowed.
    /// </summary>
    /// <param name="invoiceId">The invoice, when it is paid by its own ID instead of from the basket.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The hold that remains.</returns>
    Task<PaymentHoldDto> ReleasePaymentHoldAsync(Guid? invoiceId = null, CancellationToken cancellationToken = default);
}
