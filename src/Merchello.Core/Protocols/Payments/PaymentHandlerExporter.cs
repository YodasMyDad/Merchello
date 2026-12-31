using System.Text.RegularExpressions;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Payments.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Protocols.Payments;

/// <summary>
/// Exports Merchello payment providers as protocol payment handlers with UCP v2026-08-25
/// reverse-domain handler namespaces and available instrument types. Only methods that an agent can really pay with are
/// exported, see <see cref="IAgentPaymentProvider"/>.
/// </summary>
public partial class PaymentHandlerExporter(
    IPaymentProviderManager paymentProviderManager,
    ILogger<PaymentHandlerExporter> logger) : IPaymentHandlerExporter
{
    [GeneratedRegex("[^a-z0-9_]", RegexOptions.Compiled)]
    private static partial Regex InvalidNamespaceSegmentRegex();

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProtocolPaymentHandler>> ExportHandlersAsync(
        string protocolName,
        string? sessionId = null,
        CancellationToken ct = default)
    {
        // Align exported handlers with checkout-visible methods (respects enable/disable + dedup).
        var checkoutMethods = await paymentProviderManager.GetCheckoutPaymentMethodsAsync(ct);
        var expressMethods = await paymentProviderManager.GetExpressCheckoutMethodsAsync(ct);
        var methods = checkoutMethods
            .Concat(expressMethods)
            .GroupBy(m => $"{m.ProviderAlias}:{m.MethodAlias}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        List<ProtocolPaymentHandler> handlers = [];

        foreach (var method in methods)
        {
            try
            {
                if (!await CanTakeAgentPaymentAsync(method, ct))
                {
                    continue;
                }

                var availableInstruments = MapAvailableInstrumentTypes(method.MethodType);
                handlers.Add(new ProtocolPaymentHandler
                {
                    HandlerId = $"{method.ProviderAlias}:{method.MethodAlias}",
                    Namespace = ResolveHandlerNamespace(method.ProviderAlias, method.MethodType),
                    Name = method.DisplayName,
                    Type = MapIntegrationType(method.IntegrationType),
                    SupportsExpressCheckout = method.IsExpressCheckout,
                    AvailableInstruments = availableInstruments,
                    InstrumentSchemas = MapInstrumentSchemas(method.MethodType),
                    Config = new Dictionary<string, object>
                    {
                        ["display_name"] = method.DisplayName,
                        ["integration_type"] = MapIntegrationType(method.IntegrationType),
                        ["supports_express_checkout"] = method.IsExpressCheckout
                    }
                });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to export payment handler for provider {ProviderAlias}, method {MethodAlias}",
                    method.ProviderAlias,
                    method.MethodAlias);
            }
        }

        return handlers;
    }

    private async Task<bool> CanTakeAgentPaymentAsync(PaymentMethodDto method, CancellationToken ct)
    {
        if (InternalPaymentMethod.GetRefusal(method.ProviderAlias, method.MethodAlias, method.IntegrationType) != null)
        {
            return false;
        }

        var registered = await paymentProviderManager.GetProviderAsync(method.ProviderAlias, cancellationToken: ct);
        return registered?.Provider is IAgentPaymentProvider provider
            ? provider.CanTakeAgentPayment(method.MethodAlias)
            : method.IntegrationType == PaymentIntegrationType.DirectForm && !method.RequiresInvoiceBeforeSession;
    }

    public static string ResolveHandlerNamespace(string providerAlias, string? methodType)
    {
        var normalizedMethod = methodType?.Trim().ToLowerInvariant();
        if (normalizedMethod == PaymentMethodTypes.GooglePay)
        {
            return "com.google.pay";
        }

        if (normalizedMethod == PaymentMethodTypes.ApplePay)
        {
            return "com.apple.pay";
        }

        if (normalizedMethod == PaymentMethodTypes.AmazonPay)
        {
            return "com.amazon.pay";
        }

        var normalizedProvider = providerAlias.Trim().ToLowerInvariant();
        return normalizedProvider switch
        {
            "stripe" => "com.stripe.payments",
            "paypal" => "com.paypal.checkout",
            "braintree" => "com.braintree.payments",
            "worldpay" => "com.worldpay.payments",
            "mollie" => "com.mollie.payments",
            "quickpay" => "net.quickpay.payments",
            "shoppay" => "com.shopify.shoppay",
            "revolut" => "com.revolut.payments",
            "adyen" => "com.adyen.payments",
            "klarna" => "com.klarna.payments",
            "square" => "com.squareup.payments",
            "manual" => "io.merchello.payments.manual",
            _ => $"io.merchello.payments.{SanitizeSegment(normalizedProvider)}"
        };
    }

    private static string SanitizeSegment(string segment)
    {
        var sanitized = InvalidNamespaceSegmentRegex().Replace(segment, "_").Trim('_');
        return string.IsNullOrEmpty(sanitized) ? "custom" : sanitized;
    }

    private static string MapIntegrationType(PaymentIntegrationType type) => type switch
    {
        PaymentIntegrationType.Redirect => ProtocolPaymentHandlerTypes.Redirect,
        PaymentIntegrationType.HostedFields => ProtocolPaymentHandlerTypes.Tokenized,
        PaymentIntegrationType.Widget => ProtocolPaymentHandlerTypes.Wallet,
        PaymentIntegrationType.DirectForm => ProtocolPaymentHandlerTypes.Form,
        _ => "unknown"
    };

    private static IReadOnlyList<string>? MapAvailableInstrumentTypes(string? methodType) => methodType switch
    {
        PaymentMethodTypes.Cards => ["card"],
        PaymentMethodTypes.ApplePay => ["wallet"],
        PaymentMethodTypes.GooglePay => ["wallet"],
        PaymentMethodTypes.PayPal => ["wallet"],
        PaymentMethodTypes.Link => ["wallet"],
        PaymentMethodTypes.AmazonPay => ["wallet"],
        PaymentMethodTypes.Venmo => ["wallet"],
        PaymentMethodTypes.BankTransfer => ["bank_transfer"],
        "ideal" => ["bank_transfer"],
        PaymentMethodTypes.BuyNowPayLater => ["buy_now_pay_later"],
        PaymentMethodTypes.Manual => ["manual"],
        _ => null
    };

    private static IReadOnlyList<string>? MapInstrumentSchemas(string? methodType) => methodType switch
    {
        PaymentMethodTypes.Cards => ["card_payment_instrument"],
        PaymentMethodTypes.ApplePay => ["wallet_instrument"],
        PaymentMethodTypes.GooglePay => ["wallet_instrument"],
        PaymentMethodTypes.PayPal => ["wallet_instrument"],
        PaymentMethodTypes.Link => ["wallet_instrument"],
        PaymentMethodTypes.AmazonPay => ["wallet_instrument"],
        PaymentMethodTypes.Venmo => ["wallet_instrument"],
        PaymentMethodTypes.BankTransfer => ["bank_transfer_instrument"],
        "ideal" => ["bank_transfer_instrument"],
        PaymentMethodTypes.BuyNowPayLater => ["buy_now_pay_later_instrument"],
        _ => null
    };
}
