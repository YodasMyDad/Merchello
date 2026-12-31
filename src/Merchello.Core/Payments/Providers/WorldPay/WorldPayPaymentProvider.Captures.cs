using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.WorldPay.Models;

namespace Merchello.Core.Payments.Providers.WorldPay;

public partial class WorldPayPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Worldpay documents no key for a settlement.</remarks>
    public TimeSpan? CaptureKeyLifetime => null;

    /// <summary>
    /// Only a payment ID can be looked up, not the link data that most payments are recorded with. Without an answer the
    /// settlement is not sent again: staff check it in Worldpay's dashboard.
    /// See https://docs.worldpay.com/access/products/payment-queries/retrieve-by-payment-id
    /// </summary>
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        const int maxPaymentIdLength = 36;
        var id = request.TransactionId.Trim();
        if (_config is not { IsConfigured: true } config || id.Length > maxPaymentIdLength || !id.StartsWith("pay", StringComparison.Ordinal))
        {
            return PaymentCaptureLookup.Unknown;
        }

        var payment = await GetPaymentQueryAsync<WorldPayQueriedPayment>(
            config,
            $"{PaymentQueriesPath}/{Uri.EscapeDataString(id)}",
            cancellationToken);
        return NormalizeOutcome(payment?.LastEvent) switch
        {
            // The answer has the authorized amount, so what a partial settlement took is not known
            "settlementrequested" or "settlementrequestsubmitted" or "settlementsucceeded" when request is { Amount: null, AuthorizedAmount: { } authorized } =>
                PaymentCaptureLookup.Captured(authorized, id),
            "authorizationsucceeded" => PaymentCaptureLookup.Nothing,
            _ => PaymentCaptureLookup.Unknown
        };
    }
}
