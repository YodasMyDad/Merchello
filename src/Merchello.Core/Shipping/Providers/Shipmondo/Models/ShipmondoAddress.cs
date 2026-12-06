using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.Shipmondo.Models;

/// <summary>
/// Sender or receiver address payload for Shipmondo API v3 POST /quotes/list.
/// </summary>
public class ShipmondoAddress
{
    [JsonPropertyName("address_1")]
    public string? Address1 { get; set; }

    [JsonPropertyName("zip_code")]
    public string? ZipCode { get; set; }

    [JsonPropertyName("city")]
    public string? City { get; set; }

    [JsonPropertyName("country_code")]
    public string CountryCode { get; set; } = string.Empty;
}
