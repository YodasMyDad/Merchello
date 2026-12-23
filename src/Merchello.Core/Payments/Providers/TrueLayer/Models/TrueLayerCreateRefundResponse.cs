using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerCreateRefundResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
}
