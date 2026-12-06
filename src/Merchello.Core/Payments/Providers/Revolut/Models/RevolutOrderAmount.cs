using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Legacy nested amount object returned by older Revolut Merchant API versions.
/// </summary>
internal sealed class RevolutOrderAmount
{
    [JsonPropertyName("value")]
    public long? Value { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }
}
