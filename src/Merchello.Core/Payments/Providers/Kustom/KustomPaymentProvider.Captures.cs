using System.Net;
using System.Net.Http;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Kustom;

public partial class KustomPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>Kustom keeps keys for 24 hours: https://docs.kustom.co/order-management/idempotency-and-retries/</remarks>
    public TimeSpan? CaptureKeyLifetime => TimeSpan.FromHours(20);

    /// <inheritdoc />
    public async Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return PaymentCaptureLookup.Unknown;
        }

        var order = await FetchOrderManagementDetailsAsync(config, request.TransactionId, cancellationToken);
        var currency = string.IsNullOrWhiteSpace(order.Currency) ? request.CurrencyCode : order.Currency;
        if (!order.Success || order.CapturedAmount is not { } captured || string.IsNullOrWhiteSpace(currency))
        {
            return PaymentCaptureLookup.Unknown;
        }

        // Refunds need the order ID, so the ID of the capture is not used
        return captured > 0
            ? PaymentCaptureLookup.Captured(currencyService.FromMinorUnits(captured, currency.Trim().ToUpperInvariant()), request.TransactionId)
            : PaymentCaptureLookup.Nothing;
    }
}
