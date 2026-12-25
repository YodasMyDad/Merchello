using Braintree;
using Braintree.Exceptions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Braintree;

public partial class BraintreePaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>
    /// Braintree takes no key, but refuses a second capture: only an authorized transaction can be submitted.
    /// See https://developer.paypal.com/braintree/docs/reference/request/transaction/submit-for-settlement
    /// </remarks>
    public TimeSpan? CaptureKeyLifetime => null;

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_gateway is null || await _gateway.Transaction.FindAsync(request.TransactionId) is not { } transaction)
        {
            return PaymentCaptureLookup.Unknown;
        }

        return transaction.Status switch
        {
            TransactionStatus.SUBMITTED_FOR_SETTLEMENT or TransactionStatus.SETTLING or TransactionStatus.SETTLEMENT_PENDING or
                TransactionStatus.SETTLEMENT_CONFIRMED or TransactionStatus.SETTLED =>
                PaymentCaptureLookup.Captured(transaction.Amount ?? request.Amount ?? request.AuthorizedAmount ?? 0m, transaction.Id),
            TransactionStatus.AUTHORIZED or TransactionStatus.AUTHORIZATION_EXPIRED or TransactionStatus.VOIDED or
                TransactionStatus.SETTLEMENT_DECLINED => PaymentCaptureLookup.Nothing,
            _ => PaymentCaptureLookup.Unknown
        };
    }

    /// <summary>
    /// Whether a capture that threw may still have gone through. Braintree does not say what a 429 or a 409 means for a
    /// capture that was sent before.
    /// </summary>
    private static bool IsCaptureOutcomeUnknown(Exception exception) => exception switch
    {
        TooManyRequestsException => true,
        UnexpectedException => GetUnexpectedStatus(exception) is not { } status || !CaptureFailure.IsRefusal(status),
        _ => IsSaleOutcomeUnknown(exception)
    };
}
