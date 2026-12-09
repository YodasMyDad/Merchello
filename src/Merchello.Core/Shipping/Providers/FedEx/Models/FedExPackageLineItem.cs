using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.FedEx.Models;

public class FedExPackageLineItem
{
    [JsonPropertyName("groupPackageCount")]
    public int? GroupPackageCount { get; set; } = 1;

    [JsonPropertyName("declaredValue")]
    public FedExMoney? DeclaredValue { get; set; }

    [JsonPropertyName("weight")]
    public FedExWeight Weight { get; set; } = null!;

    [JsonPropertyName("dimensions")]
    public FedExDimensions? Dimensions { get; set; }
}
