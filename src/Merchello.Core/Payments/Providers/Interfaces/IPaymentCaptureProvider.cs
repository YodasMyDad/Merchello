using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Providers.Interfaces;

/// <summary>
/// For a payment provider that can capture an authorised payment without the risk of capturing it twice. Implement it next
/// to <see cref="IPaymentProvider"/>. Without it Merchello uses <see cref="IPaymentProvider.CapturePaymentAsync"/>, and staff
/// have to check the gateway themselves after a capture that gave no clear answer.
/// </summary>
public interface IPaymentCaptureProvider
{
    /// <summary>
    /// How long the gateway remembers the idempotency key of a capture: in that time the same capture with the same key gives
    /// the first answer. Null when it takes no key. In that time Merchello repeats a capture without a clear answer when
    /// <see cref="GetCapturedAsync"/> cannot tell what became of it.
    /// </summary>
    TimeSpan? CaptureKeyLifetime { get; }

    /// <summary>
    /// Captures an authorised payment. When the gateway may have captured but gave no clear answer (a timeout, a 5xx, a
    /// dropped connection, an answer that cannot be read, "still in progress", or a status that the gateway does not
    /// explain), return a failure with <see cref="PaymentCaptureErrorCodes.OutcomeUnknown"/>, never an ordinary failure.
    /// </summary>
    Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the gateway how much of the payment has been captured. Return <see cref="PaymentCaptureLookup.Unknown"/> when it
    /// cannot tell. <see cref="PaymentCaptureLookup.Nothing"/>, 15 minutes or more after the last request, lets Merchello
    /// send a new capture with a new key.
    /// </summary>
    Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the customer back what was authorised and not captured, after a capture of less than the authorised amount.
    /// </summary>
    /// <returns>
    /// True when the rest is released, by this call or by the gateway itself. False when staff have to release it, or it
    /// ends when the authorisation expires.
    /// </returns>
    Task<bool> ReleaseRemainderAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) => Task.FromResult(false);
}
