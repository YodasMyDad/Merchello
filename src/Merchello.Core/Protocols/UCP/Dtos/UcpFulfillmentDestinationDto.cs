using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Fulfillment destination per UCP v2026-08-25 shipping_destination.json / fulfillment_destination.json.
/// Carries flat postal_address fields alongside <c>type</c> ("shipping_address" | "location") and <c>id</c>.
/// </summary>
public class UcpFulfillmentDestinationDto
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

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

    public UcpAddressDto ToAddressDto() => new()
    {
        FirstName = FirstName,
        LastName = LastName,
        StreetAddress = StreetAddress,
        ExtendedAddress = ExtendedAddress,
        AddressLocality = AddressLocality,
        AddressRegion = AddressRegion,
        PostalCode = PostalCode,
        AddressCountry = AddressCountry,
        PhoneNumber = PhoneNumber
    };
}
