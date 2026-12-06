using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Available payment instrument entry per UCP v2026-08-25 available_payment_instrument.json.
/// </summary>
public record UcpAvailablePaymentInstrument
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("constraints")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Constraints { get; init; }
}
