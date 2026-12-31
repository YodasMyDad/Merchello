using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerProviderSelectionRequest
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "user_selected";

    [JsonPropertyName("filter")]
    public TrueLayerProviderFilterRequest? Filter { get; set; }
}
