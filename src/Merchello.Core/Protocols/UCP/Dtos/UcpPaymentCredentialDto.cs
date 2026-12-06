using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Payment credential submitted inside a payment instrument per UCP v2026-08-25 payment_credential.json / token_credential.json.
/// Unidirectional: never echoed back in responses.
/// </summary>
public class UcpPaymentCredentialDto
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
}
