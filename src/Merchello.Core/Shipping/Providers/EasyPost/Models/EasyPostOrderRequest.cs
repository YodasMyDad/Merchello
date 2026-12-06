using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Root request wrapper for EasyPost POST /v2/orders.
/// </summary>
public class EasyPostOrderRequest
{
    [JsonPropertyName("order")]
    public EasyPostOrderPayload Order { get; set; } = null!;
}
