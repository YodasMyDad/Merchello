using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Problem details error payload returned by DHL Express MyDHL API.
/// </summary>
public class DhlErrorResponse
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("detail")]
    public string? Detail { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("additionalDetails")]
    public List<string>? AdditionalDetails { get; set; }
}
