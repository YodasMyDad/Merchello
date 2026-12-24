using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Stripe;

namespace Merchello.Core.Payments.Providers.Stripe;

public partial class StripePaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Stripe keeps keys for at least 24 hours: https://docs.stripe.com/api/idempotent_requests</remarks>
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var payment = await new PaymentIntentService(CreateStripeClient(config)).GetAsync(request.TransactionId, cancellationToken: cancellationToken);
        return payment switch
        {
            { AmountReceived: > 0 } => PaymentCaptureLookup.Captured(ConvertFromStripeAmount(payment.AmountReceived, payment.Currency), payment.Id),
            { Status: "requires_capture" or "canceled" } => PaymentCaptureLookup.Nothing,
            _ => PaymentCaptureLookup.Unknown
        };
    }

    /// <summary>
    /// Whether a capture may have gone through although it ended with this error. Unlike for a charge, 409 and 429 can mean
    /// that an earlier request for the same payment is still running. 402 is a refusal: https://docs.stripe.com/api/errors
    /// </summary>
    private static bool HasNoClearCaptureAnswer(Exception ex, CancellationToken cancellationToken) =>
        ex is StripeException stripeException
            ? IsKeyReused(stripeException) || !((int)stripeException.HttpStatusCode == 402 || CaptureFailure.IsRefusal((int)stripeException.HttpStatusCode))
            : HasNoClearAnswer(ex, cancellationToken);

    /// <remarks>
    /// Stripe releases the rest itself: https://docs.stripe.com/payments/place-a-hold-on-a-payment-method
    /// </remarks>
    public Task<bool> ReleaseRemainderAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
}
