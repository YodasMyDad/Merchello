using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Error detail payload returned by EasyPost API v2.
/// </summary>
public class EasyPostErrorDetail
{
    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("errors")]
    public List<EasyPostErrorItem>? Errors { get; set; }
}
