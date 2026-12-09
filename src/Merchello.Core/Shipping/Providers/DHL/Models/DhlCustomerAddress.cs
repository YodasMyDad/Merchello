using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Shipper or receiver address details for DHL Express MyDHL API rate requests.
/// </summary>
public class DhlCustomerAddress
{
    [JsonPropertyName("postalCode")]
    public string PostalCode { get; set; } = string.Empty;

    [JsonPropertyName("cityName")]
    public string CityName { get; set; } = string.Empty;

    [JsonPropertyName("countryCode")]
    public string CountryCode { get; set; } = string.Empty;

    [JsonPropertyName("provinceCode")]
    public string? ProvinceCode { get; set; }

    [JsonPropertyName("addressLine1")]
    public string? AddressLine1 { get; set; }

    [JsonPropertyName("addressLine2")]
    public string? AddressLine2 { get; set; }
}
