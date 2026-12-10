using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Payment attempt entry on a Revolut Merchant API order or refund response.
/// </summary>
internal sealed class RevolutOrderPayment
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonPropertyName("decline_reason")]
    public string? DeclineReason { get; init; }

    [JsonPropertyName("captured_amount")]
    public long? CapturedAmount { get; init; }
}
