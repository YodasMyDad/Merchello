using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Payment instrument per UCP v2026-08-25 payment_instrument.json#/$defs/selected_payment_instrument.
/// </summary>
public class UcpPaymentInstrumentDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("handler_id")]
    public string? HandlerId { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("selected")]
    public bool? Selected { get; set; }

    [JsonPropertyName("billing_address")]
    public UcpAddressDto? BillingAddress { get; set; }

    [JsonPropertyName("credential")]
    public UcpPaymentCredentialDto? Credential { get; set; }

    [JsonPropertyName("display")]
    public Dictionary<string, object>? Display { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
}
