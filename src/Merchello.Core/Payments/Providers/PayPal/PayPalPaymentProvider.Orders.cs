using Microsoft.Extensions.Logging;
using PaypalServerSdk.Standard.Exceptions;
using PaypalServerSdk.Standard.Http.Response;
using PaypalServerSdk.Standard.Models;

namespace Merchello.Core.Payments.Providers.PayPal;

public partial class PayPalPaymentProvider
{
    /// <summary>
    /// Creates the order. When the business account may not save payment methods and only the shopper asked for it, the order
    /// is created without saving, so that the wish does not stop the sale.
    /// </summary>
    private async Task<ApiResponse<Order>> CreateOrderAsync(
        CreateOrderInput input,
        bool isSavingOptional,
        CancellationToken cancellationToken)
    {
        var orders = _client!.OrdersController;
        try
        {
            return await orders.CreateOrderAsync(input, cancellationToken);
        }
        catch (ApiException ex) when (isSavingOptional && HasIssue(ex, SavingNotAllowed))
        {
            _logger?.LogWarning(
                "PayPal does not allow this business account to save payment methods ({Issue}), so the order goes on without saving. " +
                "Ask PayPal to approve the account for saved payment methods, or switch off vaulting for PayPal in Merchello.",
                SavingNotAllowed);

            input.Body.PaymentSource.Paypal.Attributes = null;
            // PayPal would repeat its answer for the same ID
            input.PaypalRequestId = TruncateRequestId($"nosave-{Guid.NewGuid():N}");
            return await orders.CreateOrderAsync(input, cancellationToken);
        }
    }
}
