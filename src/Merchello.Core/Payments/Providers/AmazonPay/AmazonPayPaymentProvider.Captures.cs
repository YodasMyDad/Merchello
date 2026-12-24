using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.AmazonPay;

public partial class AmazonPayPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Amazon keeps keys for good: https://developer.amazon.com/docs/amazon-pay-api-v2/idempotency.html</remarks>
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var client = CreateClient(config);
        var charge = await Task.Run(() => client.GetCharge(request.TransactionId.Trim()), cancellationToken);
        if (!charge.Success)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var amount = charge.CaptureAmount?.Amount ?? request.Amount ?? request.AuthorizedAmount ?? 0m;
        return charge.StatusDetails?.State?.Trim().ToLowerInvariant() switch
        {
            "captured" or "completed" => PaymentCaptureLookup.Captured(amount, charge.ChargeId),
            "captureinitiated" => PaymentCaptureLookup.Captured(amount, charge.ChargeId, isPending: true),
            "authorizationinitiated" or "authorized" or "declined" or "canceled" => PaymentCaptureLookup.Nothing,
            _ => PaymentCaptureLookup.Unknown
        };
    }
}
