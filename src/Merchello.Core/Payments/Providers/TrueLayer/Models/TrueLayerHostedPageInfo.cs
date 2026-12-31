using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerHostedPageInfo
{
    [JsonPropertyName("uri")]
    public string? Uri { get; set; }
}
