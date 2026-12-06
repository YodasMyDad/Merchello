using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Error response returned by the Quickpay Payment API v10.
/// </summary>
internal sealed class QuickpayErrorResponse
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("error_code")]
    public JsonElement? ErrorCode { get; set; }

    [JsonPropertyName("errors")]
    public JsonElement? Errors { get; set; }
}
