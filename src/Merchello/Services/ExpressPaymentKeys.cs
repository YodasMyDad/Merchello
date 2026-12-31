using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;

namespace Merchello.Services;

/// <summary>
/// The names under which Merchello and the gateway know one express payment.
/// </summary>
internal static class ExpressPaymentKeys
{
    internal const string ProviderDataKey = "idempotencyKey";

    /// <summary>
    /// The same wallet approval for the same basket is the same payment, also when checkout has replaced the invoice.
    /// </summary>
    internal static string GetKey(Guid basketId, string providerAlias, string? methodAlias, string paymentToken) =>
        "express_" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{basketId}:{providerAlias}:{methodAlias}:{paymentToken}")))[..24];

    /// <summary>
    /// The key the gateway gets. PayPal and Braintree repeat a refusal for its key, so a payment that surely failed needs a
    /// new one. Until then every request asks about the same payment.
    /// </summary>
    internal static string GetGatewayKey(string key, PaymentAttemptClaim? claim) =>
        claim?.Attempt?.StartedUtc is { } startedUtc
            ? $"{key}-{startedUtc.ToString("yyMMddHHmmssfff", CultureInfo.InvariantCulture)}"
            : key;

    /// <summary>
    /// The transaction ID of a payment for which the gateway gave none.
    /// </summary>
    internal static string GetFallbackTransactionId(Guid invoiceId, string providerAlias, string? methodAlias, string paymentToken) =>
        "express_" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{invoiceId}:{providerAlias}:{methodAlias}:{paymentToken}")))[..16];

    /// <summary>
    /// What staff can search for at the gateway. A wallet token is a secret of the shopper, but the order of PayPal and the
    /// payment of Stripe exist before the charge and are no secret.
    /// </summary>
    internal static string? GetGatewayReference(ExpressCheckoutResult result, string providerAlias, string paymentToken) =>
        !string.IsNullOrWhiteSpace(result.GatewayReference)
            ? result.GatewayReference.Trim()
            : string.Equals(providerAlias, Constants.PaymentProviders.Aliases.PayPal, StringComparison.OrdinalIgnoreCase) ||
              paymentToken.StartsWith("pi_", StringComparison.Ordinal)
                ? paymentToken.Trim()
                : null;
}
