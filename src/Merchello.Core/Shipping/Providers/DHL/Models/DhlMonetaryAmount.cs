using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Declared customs value entry for DHL Express MyDHL API rate requests.
/// </summary>
public class DhlMonetaryAmount
{
    [JsonPropertyName("typeCode")]
    public string TypeCode { get; set; } = "declaredValue";

    [JsonPropertyName("value")]
    public decimal Value { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = "USD";
}
