using System.Net;
using System.Text.Json;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Kustom;

public partial class KustomPaymentProvider : IPaymentAcknowledgementProvider
{
    /// <summary>
    /// Kustom pushes an order until it is acknowledged, for 48 hours at most:
    /// https://docs.kustom.co/checkout/integrate/confirmation-and-push.md
    /// </summary>
    public async Task AcknowledgePaymentAsync(string transactionId, CancellationToken cancellationToken = default)
    {
        if (_config is { } config && !string.IsNullOrWhiteSpace(transactionId))
        {
            await AcknowledgeOrderAsync(config, transactionId, cancellationToken);
        }
    }

    /// <summary>
    /// The invoice that a callback URL was made for, or null when the URL proves nothing. Checkouts that were opened in
    /// 2.14.2 or older have a push URL with only the order and a token made with the webhook secret, so the order tells the invoice.
    /// </summary>
    /// <exception cref="HttpRequestException">Kustom could not be asked, so the push has to come again.</exception>
    private async Task<Guid?> FindTrustedInvoiceIdAsync(IDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        if (GetTrustedCallbackInvoiceId(headers) is { } invoiceId)
        {
            return invoiceId;
        }

        if (_config is not { WebhookSecret.Length: > 0 } config ||
            GetCallbackQueryValue(headers, "invoice") is not null ||
            GetCallbackQueryValue(headers, "kustom_order_id") is not { Length: > 0 } orderId ||
            GetCallbackQueryValue(headers, "token") is not { Length: 64 } token)
        {
            return null;
        }

        var order = await FetchPlacedOrderAsync(config, orderId, cancellationToken);
        if (!order.Success && order.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.BadRequest))
        {
            throw new HttpRequestException(order.ErrorMessage ?? "Kustom order lookup failed.");
        }

        return Guid.TryParse(order.MerchantReference1, out var orderInvoiceId) &&
               FixedTimeEqualsExact(ComputeHmacSha256Hex(orderInvoiceId.ToString("N"), config.WebhookSecret), token)
            ? orderInvoiceId
            : null;
    }

    /// <summary>The order is in the URL of a push. What its body holds is not documented, so anything is fine.</summary>
    private static JsonDocument ParseCallbackBody(string payload, bool isTrustedUrl)
    {
        if (!isTrustedUrl)
        {
            return JsonDocument.Parse(payload);
        }

        try
        {
            var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
        }

        return JsonDocument.Parse("{}");
    }
}
