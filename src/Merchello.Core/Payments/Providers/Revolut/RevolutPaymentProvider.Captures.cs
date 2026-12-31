using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Revolut;

public partial class RevolutPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Merchello knows of no key for a capture at Revolut, so it looks the order up first.</remarks>
    public TimeSpan? CaptureKeyLifetime => null;

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { IsConfigured: true } config ||
            await FetchOrderAsync(config, request.TransactionId, "capture lookup", cancellationToken) is not { } order)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var currency = ResolveOrderCurrency(order, request.CurrencyCode?.Trim().ToUpperInvariant());
        return order.State?.Trim().ToLowerInvariant() switch
        {
            "completed" when !string.IsNullOrWhiteSpace(currency) && ResolveCapturedMinorAmount(order) is > 0 and var captured =>
                PaymentCaptureLookup.Captured(FromMinorUnits(captured, currency), order.Id),
            // Revolut's order does not have to say how much was captured. An order can be captured once, so it was this.
            "completed" when request.Amount is > 0m and var requested => PaymentCaptureLookup.Captured(requested, order.Id),
            "authorised" or "authorized" or "failed" or "cancelled" or "canceled" => PaymentCaptureLookup.Nothing,
            _ => PaymentCaptureLookup.Unknown
        };
    }
}
