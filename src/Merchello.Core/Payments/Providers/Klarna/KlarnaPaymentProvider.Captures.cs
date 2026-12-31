using System.Net;
using System.Net.Http;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Klarna;

public partial class KlarnaPaymentProvider : IPaymentCaptureProvider
{
    /// <remarks>
    /// Klarna keeps keys for 24 hours:
    /// https://docs.klarna.com/acquirer/klarna/get-started/integration-resilience/escalation-and-retry-policy/
    /// </remarks>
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

    /// <remarks>
    /// https://docs.klarna.com/acquirer/klarna/after-payments/order-management/manage-orders-with-the-api/refund-orders-and-manage-authorizations/
    /// </remarks>
    public async Task<bool> ReleaseRemainderAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default)
    {
        if (_config is not { } config)
        {
            return false;
        }

        using var response = await SendAsync(
            config,
            HttpMethod.Post,
            $"ordermanagement/v1/orders/{Uri.EscapeDataString(request.TransactionId)}/release-remaining-authorization",
            payload: null,
            idempotencyKey: Guid.NewGuid().ToString("N"),
            cancellationToken);
        return response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK;
    }
}
