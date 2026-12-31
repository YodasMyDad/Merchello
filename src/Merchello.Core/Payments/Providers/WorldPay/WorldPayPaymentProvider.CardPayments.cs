using System.Net;
using Merchello.Core.Payments.Providers.WorldPay.Models;

namespace Merchello.Core.Payments.Providers.WorldPay;

/// <summary>
/// Up to 2.14.2 Merchello took payments with WorldPay's Card Payments API, and now with its Payments API. WorldPay does not
/// say that link data of the one is good for the other, so a payment is changed where it was made.
/// See https://docs.worldpay.com/access/products/card-payments/openapi/manage-payments
/// and https://docs.worldpay.com/access/products/payments/openapi/manage-payments
/// </summary>
public partial class WorldPayPaymentProvider
{
    private const string CardPaymentsMediaType = "application/vnd.worldpay.payments-v7+json";

    /// <summary>
    /// Starts the transaction ID of a payment that the Payments API made. Link data has no colon, and older payments have
    /// their link data only.
    /// </summary>
    private const string PaymentsApiMarker = "api:";

    // Names of the Payments API
    private const string SettleAction = "settlements";
    private const string PartialSettleAction = "partialSettlements";
    private const string CancelAction = "cancellations";
    private const string RefundAction = "refunds";
    private const string PartialRefundAction = "partialRefunds";

    private static string? MarkPaymentsApi(string? linkData) =>
        linkData is null ? null : PaymentsApiMarker + linkData;

    private static WorldPayPaymentAddress ReadAddress(string transactionId) =>
        transactionId.StartsWith(PaymentsApiMarker, StringComparison.Ordinal)
            ? new WorldPayPaymentAddress(transactionId[PaymentsApiMarker.Length..], IsCardPayments: false)
            // Saved as it was in WorldPay's address, so it can be encoded already
            : new WorldPayPaymentAddress(Uri.UnescapeDataString(transactionId), IsCardPayments: true);

    private static HttpRequestMessage CreateActionRequest(
        WorldPayConfig config,
        WorldPayPaymentAddress address,
        string action,
        string correlationId,
        object? body = null,
        string? idempotencyKey = null)
    {
        if (!address.IsCardPayments)
        {
            // Only a cancellation needs a body without having anything to say
            return CreateHttpRequest(
                config,
                HttpMethod.Post,
                BuildActionUrl(address.LinkData, action),
                body ?? (action == CancelAction ? new { } : null));
        }

        var path = action switch
        {
            SettleAction => "payments/settlements/full",
            PartialSettleAction => "payments/settlements/partials",
            CancelAction => "payments/authorizations/cancellations",
            RefundAction => "payments/settlements/refunds/full",
            PartialRefundAction => "payments/settlements/refunds/partials",
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null)
        };
        var request = CreateHttpRequest(
            config,
            HttpMethod.Post,
            $"{path}/{Uri.EscapeDataString(address.LinkData)}",
            body,
            CardPaymentsMediaType);
        request.Headers.TryAddWithoutValidation("WP-CorrelationId", correlationId);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.Trim());
        }

        return request;
    }

    /// <summary>
    /// The link data for refunds in the answer to a settlement. It is another one than the authorization's.
    /// See https://docs.worldpay.com/access/products/card-payments/manage-payments
    /// </summary>
    private static string? ReadCardPaymentsRefundLink(string responseBody) =>
        TryDeserialize<WorldPayQueriedPayment>(responseBody)?.Links?.Values
            .Select(link => ReadHref(link)?.Split('?', '#')[0].TrimEnd('/'))
            .OfType<string>()
            .Where(href => href.Contains("/settlements/refunds/", StringComparison.OrdinalIgnoreCase))
            .Select(ReadLastSegment)
            .FirstOrDefault(linkData => linkData.Length > 0);

    private static string ReadLastSegment(string href) =>
        Uri.UnescapeDataString(href[(href.LastIndexOf('/') + 1)..]).Trim();

    /// <summary>
    /// What WorldPay says about a request that failed, and what staff can do when it does not know an older payment.
    /// </summary>
    private static string? DescribeFailure(WorldPayPaymentAddress address, HttpStatusCode statusCode, WorldPayErrorResponse? error)
    {
        var isUnknown = statusCode == HttpStatusCode.NotFound || error?.ErrorName == "urlContainsInvalidValue";
        return address.IsCardPayments && isUnknown
            ? "WorldPay does not know this payment at the address for payments made with an earlier version of Merchello, and nothing was changed. " +
              "Use the WorldPay dashboard and record it here by hand." +
              (string.IsNullOrWhiteSpace(error?.Message) ? null : $" WorldPay said: {error.Message}")
            : error?.Message;
    }
}
