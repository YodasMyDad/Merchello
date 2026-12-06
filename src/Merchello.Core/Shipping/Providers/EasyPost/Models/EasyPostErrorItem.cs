using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Field-level validation error entry returned by EasyPost API v2.
/// </summary>
public class EasyPostErrorItem
{
    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}
