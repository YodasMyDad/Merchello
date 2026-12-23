using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerProviderFilterRequest
{
    [JsonPropertyName("countries")]
    public List<string>? Countries { get; set; }

    [JsonPropertyName("release_channel")]
    public string? ReleaseChannel { get; set; }
}
