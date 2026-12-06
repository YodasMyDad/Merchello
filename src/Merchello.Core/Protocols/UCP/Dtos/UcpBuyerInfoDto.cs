using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Buyer information per UCP v2026-08-25 buyer.json + buyer_consent.json.
/// Shipping address is supplied via <c>fulfillment.methods[].destinations[]</c>,
/// and billing address is supplied via <c>payment.instruments[].billing_address</c>.
/// </summary>
public class UcpBuyerInfoDto
{
    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("phone_number")]
    public string? PhoneNumber { get; set; }

    [JsonPropertyName("consent")]
    public Dictionary<string, UcpConsentPurposeDto>? Consent { get; set; }
}
