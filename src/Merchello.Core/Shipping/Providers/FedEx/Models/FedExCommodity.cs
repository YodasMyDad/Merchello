using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

/// <summary>
/// Customs commodity line item for FedEx international rate quotes.
/// </summary>
public class FedExCommodity
{
    [JsonPropertyName("description")]
    public string Description { get; set; } = "Merchandise";

    [JsonPropertyName("weight")]
    public FedExWeight Weight { get; set; } = null!;

    [JsonPropertyName("quantity")]
    public int Quantity { get; set; } = 1;

    [JsonPropertyName("quantityUnits")]
    public string QuantityUnits { get; set; } = "PCS";

    [JsonPropertyName("numberOfPieces")]
    public int NumberOfPieces { get; set; } = 1;

    [JsonPropertyName("customsValue")]
    public FedExMoney CustomsValue { get; set; } = null!;
}
