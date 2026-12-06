using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Error response returned by the Revolut Merchant API.
/// </summary>
internal sealed class RevolutErrorResponse
{
    [JsonPropertyName("code")]
    public JsonElement? Code { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("errorId")]
    public string? ErrorId { get; init; }
}
