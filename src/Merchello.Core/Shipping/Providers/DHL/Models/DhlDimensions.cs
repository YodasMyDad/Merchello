using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Package dimensions in centimeters for DHL Express MyDHL API metric requests.
/// </summary>
public class DhlDimensions
{
    [JsonPropertyName("length")]
    public decimal Length { get; set; }

    [JsonPropertyName("width")]
    public decimal Width { get; set; }

    [JsonPropertyName("height")]
    public decimal Height { get; set; }
}
