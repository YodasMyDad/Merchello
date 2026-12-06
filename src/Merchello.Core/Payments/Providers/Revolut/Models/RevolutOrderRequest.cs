using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Request payload for creating an order in the Revolut Merchant API.
/// </summary>
internal sealed class RevolutOrderRequest
{
    [JsonPropertyName("amount")]
    public long Amount { get; init; }

    [JsonPropertyName("currency")]
    public required string Currency { get; init; }

    [JsonPropertyName("capture_mode")]
    public string? CaptureMode { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("merchant_order_ext_ref")]
    public string? MerchantOrderExtRef { get; init; }

    [JsonPropertyName("customer")]
    public RevolutCustomer? Customer { get; init; }

    [JsonPropertyName("redirect_url")]
    public string? RedirectUrl { get; init; }
}
