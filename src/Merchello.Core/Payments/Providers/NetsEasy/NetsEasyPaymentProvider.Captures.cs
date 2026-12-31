using System.Net;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.NetsEasy;

public partial class NetsEasyPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>
    /// Nexi does not say for how long it remembers a key:
    /// https://developer.nexigroup.com/nexi-checkout/en-EU/api/payment-v1/
    /// </remarks>
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(1);

    /// <summary>
    /// Nexi answers 402 for charges that did not go through, and for ones that were made before. The code tells which:
    /// 1001 is more than was reserved, 1010 an expired reservation, 1020 a refusal by the payment method.
    /// See https://developer.nexigroup.com/nexi-checkout/en-EU/api/
    /// </summary>
    private static bool IsRefusedCharge(HttpStatusCode statusCode, string answer)
    {
        if (statusCode != HttpStatusCode.PaymentRequired)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(answer);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("code", out var code) &&
                code.ToString() is "1001" or "1010" or "1020";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config || string.IsNullOrWhiteSpace(config.SecretKey))
        {
            return PaymentCaptureLookup.Unknown;
        }

        var payment = await FetchPaymentSummaryAsync(config, request.TransactionId, cancellationToken);
        var currency = string.IsNullOrWhiteSpace(payment.Currency) ? request.CurrencyCode : payment.Currency;
        if (!payment.Success || payment is { ChargedAmount: <= 0, ReservedAmount: <= 0 } || string.IsNullOrWhiteSpace(currency))
        {
            return PaymentCaptureLookup.Unknown;
        }

        // Refunds and webhooks use the payment ID, so the ID of the charge is not used
        return payment.ChargedAmount > 0
            ? PaymentCaptureLookup.Captured(
                currencyService.FromMinorUnits(payment.ChargedAmount, currency.Trim().ToUpperInvariant()),
                request.TransactionId)
            : PaymentCaptureLookup.Nothing;
    }

    /// <remarks>The charge was sent with "finalCharge", which releases the rest.</remarks>
    public Task<bool> ReleaseRemainderAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
}
