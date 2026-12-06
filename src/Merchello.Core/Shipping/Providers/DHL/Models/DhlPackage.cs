using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Package weight (kg) and dimensions (cm) entry for DHL Express MyDHL API rate requests.
/// </summary>
public class DhlPackage
{
    [JsonPropertyName("weight")]
    public decimal Weight { get; set; }

    [JsonPropertyName("dimensions")]
    public DhlDimensions Dimensions { get; set; } = null!;
}
