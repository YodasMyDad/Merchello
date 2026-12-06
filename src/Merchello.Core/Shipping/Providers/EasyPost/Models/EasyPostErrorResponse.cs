using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Root error envelope returned by EasyPost API v2.
/// </summary>
public class EasyPostErrorResponse
{
    [JsonPropertyName("error")]
    public EasyPostErrorDetail? Error { get; set; }
}
