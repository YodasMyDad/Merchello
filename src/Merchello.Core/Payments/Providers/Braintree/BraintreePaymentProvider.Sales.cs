using Microsoft.Extensions.Logging;
using Braintree;

namespace Merchello.Core.Payments.Providers.Braintree;

public partial class BraintreePaymentProvider
{
    private const int ApiRequestKeyNotAllowed = 915231;

    /// <summary>
    /// Sends a sale. With an ApiRequestKey Braintree answers a repeated request with its first answer for 30 days, instead of
    /// charging again. An account that may not use keys gets the sale without one: the first request was refused before
    /// anything was charged, and a payment nonce works only once. A saved card can be charged again, so there the refusal stays.
    /// The code is <c>ValidationErrorCode.API_REQUEST_KEY_NOT_ALLOWED</c> of Braintree's own package.
    /// See https://developer.paypal.com/braintree/graphql/integration_guides/idempotency/
    /// </summary>
    /// <param name="gateway">The gateway.</param>
    /// <param name="request">The sale.</param>
    /// <param name="onSendWithoutKey">Called before the sale is sent without a key.</param>
    private async Task<Result<Transaction>> SendSaleAsync(IBraintreeGateway gateway, TransactionRequest request, Action? onSendWithoutKey = null)
    {
        var result = await gateway.Transaction.SaleAsync(request);
        if (request.ApiRequestKey == null ||
            result.IsSuccess() ||
            result.Errors?.DeepAll().Any(e => (int)e.Code == ApiRequestKeyNotAllowed) != true)
        {
            return result;
        }

        if (request.PaymentMethodNonce == null)
        {
            logger.LogError(
                "This Braintree account does not accept API request keys, so the saved payment method was not charged for order {OrderId}: a repeated request could charge it twice. Ask Braintree to enable them.",
                request.OrderId);
            return result;
        }

        logger.LogWarning(
            "This Braintree account does not accept API request keys, so a repeated request for order {OrderId} cannot be recognised. Ask Braintree to enable them.",
            request.OrderId);
        request.ApiRequestKey = null;
        onSendWithoutKey?.Invoke();
        return await gateway.Transaction.SaleAsync(request);
    }
}
