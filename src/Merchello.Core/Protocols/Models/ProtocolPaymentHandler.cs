using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Protocol-agnostic representation of a payment handler exported by Merchello.
/// </summary>
public class ProtocolPaymentHandler
{
    /// <summary>
    /// Unique handler identifier (e.g., "stripe:card", "manual:manual").
    /// Corresponds to the <c>id</c> field in UCP v2026-08-25 payment_handler.json.
    /// </summary>
    [JsonPropertyName("handler_id")]
    public required string HandlerId { get; init; }

    /// <summary>
    /// Reverse-domain payment handler namespace key used in UCP <c>ucp.payment_handlers</c> map
    /// (e.g., "com.stripe.payments", "com.paypal.checkout", "io.merchello.payments.manual").
    /// </summary>
    [JsonPropertyName("namespace")]
    public string Namespace { get; init; } = string.Empty;

    /// <summary>
    /// Display name for the payment method.
    /// </summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>
    /// Handler integration type: redirect, tokenized, wallet, form.
    /// </summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    /// <summary>
    /// Whether this handler supports express checkout flows.
    /// </summary>
    [JsonPropertyName("supports_express_checkout")]
    public bool SupportsExpressCheckout { get; init; }

    /// <summary>
    /// Supported instrument types per UCP v2026-08-25 available_payment_instrument.json
    /// (e.g., "card", "wallet", "bank_transfer", "buy_now_pay_later", "manual").
    /// </summary>
    [JsonPropertyName("available_instruments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AvailableInstruments { get; init; }

    /// <summary>
    /// Legacy instrument schema identifiers (retained for internal mapping compatibility).
    /// </summary>
    [JsonPropertyName("instrument_schemas")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? InstrumentSchemas { get; init; }

    /// <summary>
    /// Protocol-specific configuration.
    /// </summary>
    [JsonPropertyName("config")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Config { get; init; }

    /// <summary>
    /// Tokenization specification for the handler.
    /// </summary>
    [JsonPropertyName("tokenization")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PaymentTokenization? Tokenization { get; init; }
}
