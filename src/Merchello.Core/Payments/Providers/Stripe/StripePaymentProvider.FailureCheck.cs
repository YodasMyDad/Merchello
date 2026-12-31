using Merchello.Core.Payments.Providers.Interfaces;
using Stripe;

namespace Merchello.Core.Payments.Providers.Stripe;

public partial class StripePaymentProvider : IPaymentFailureCheckProvider
{
    /// <summary>
    /// A payment can succeed after an attempt failed, and "Stripe doesn't guarantee the delivery of events in the order that
    /// they're generated": https://docs.stripe.com/webhooks
    /// </summary>
    public async Task<bool> IsStillPaidAsync(string transactionId, CancellationToken cancellationToken = default)
    {
        if (!transactionId.StartsWith("pi_", StringComparison.Ordinal))
        {
            return false;
        }

        var config = _config ?? throw new InvalidOperationException("Stripe is not configured.");
        var payment = await new PaymentIntentService(CreateStripeClient(config)).GetAsync(transactionId, cancellationToken: cancellationToken);
        return payment.Status is "succeeded" or "requires_capture";
    }
}
