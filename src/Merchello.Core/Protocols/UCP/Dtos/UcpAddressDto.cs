using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Postal address per UCP v2026-08-25 postal_address.json.
/// </summary>
public class UcpAddressDto
{
    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("street_address")]
    public string? StreetAddress { get; set; }

    [JsonPropertyName("extended_address")]
    public string? ExtendedAddress { get; set; }

    [JsonPropertyName("address_locality")]
    public string? AddressLocality { get; set; }

    [JsonPropertyName("address_region")]
    public string? AddressRegion { get; set; }

    [JsonPropertyName("postal_code")]
    public string? PostalCode { get; set; }

    [JsonPropertyName("address_country")]
    public string? AddressCountry { get; set; }

    [JsonPropertyName("phone_number")]
    public string? PhoneNumber { get; set; }
}
