using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Quickpay;

public partial class QuickpayPaymentProvider : IPaymentFailureCheckProvider
{
    /// <summary>
    /// Quickpay sends a callback up to 24 times, so one about a declined attempt can arrive long after a later attempt was
    /// paid: https://learn.quickpay.net/tech-talk/api/callback/
    /// </summary>
    public async Task<bool> IsStillPaidAsync(string transactionId, CancellationToken cancellationToken = default)
    {
        if (_config is not { BasicAuthCredentials: { } credentials })
        {
            throw new InvalidOperationException("Quickpay is not configured.");
        }

        var (payment, errorMessage, _, isUnconfirmed) = await FetchPaymentAsync(transactionId, credentials, cancellationToken);
        if (isUnconfirmed)
        {
            throw new InvalidOperationException($"Quickpay did not say whether payment {transactionId} is paid: {errorMessage}");
        }

        return payment?.Currency is { Length: > 0 } currency &&
               ReadPaymentState(payment, currency.Trim().ToUpperInvariant()) is { EventType: WebhookEventType.PaymentCompleted };
    }
}
