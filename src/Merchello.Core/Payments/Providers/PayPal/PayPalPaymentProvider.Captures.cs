using System.Globalization;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using PaypalServerSdk.Standard.Models;

namespace Merchello.Core.Payments.Providers.PayPal;

public partial class PayPalPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>
    /// PayPal repeats the latest status for the same PayPal-Request-Id, but does not say for how long.
    /// See https://developer.paypal.com/api/rest/reference/idempotency/
    /// </remarks>
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(1);

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_client is not { } client)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var authorization = (await client.PaymentsController.GetAuthorizedPaymentAsync(
            new GetAuthorizedPaymentInput { AuthorizationId = request.TransactionId },
            cancellationToken)).Data;
        if (authorization?.Status is AuthorizationStatus.Created or AuthorizationStatus.Voided or AuthorizationStatus.Denied)
        {
            return PaymentCaptureLookup.Nothing;
        }

        // An authorization does not list its captures, its order does
        if (authorization?.SupplementaryData?.RelatedIds?.OrderId is not { Length: > 0 } orderId)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var order = (await client.OrdersController.GetOrderAsync(new GetOrderInput { Id = orderId }, cancellationToken)).Data;
        var captures = (order?.PurchaseUnits ?? [])
            .SelectMany(unit => unit.Payments?.Captures ?? [])
            .Where(capture => capture.Status is not (null or CaptureStatus.Declined or CaptureStatus.Failed))
            .ToList();
        var amount = captures.Sum(capture =>
            decimal.TryParse(capture.Amount?.MValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0m);

        return amount > 0m
            ? PaymentCaptureLookup.Captured(
                amount,
                captures[^1].Id,
                captures.Any(capture => capture.Status == CaptureStatus.Pending),
                replacePaymentTransactionId: true)
            : PaymentCaptureLookup.Unknown;
    }
}
