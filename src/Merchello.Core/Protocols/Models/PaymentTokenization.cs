using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Tokenization specification for a payment handler.
/// </summary>
public class PaymentTokenization
{
    /// <summary>
    /// Tokenization type: PUSH, PULL
    /// </summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    /// <summary>
    /// Payment gateway (stripe, braintree, etc.)
    /// </summary>
    [JsonPropertyName("gateway")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Gateway { get; init; }

    /// <summary>
    /// Merchant ID at the gateway.
    /// </summary>
    [JsonPropertyName("gateway_merchant_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GatewayMerchantId { get; init; }
}
