using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Payment resource returned by Quickpay API v10 endpoints and callback webhooks.
/// </summary>
internal sealed class QuickpayPaymentResponse
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("order_id")]
    public string? OrderId { get; set; }

    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; }

    [JsonPropertyName("test_mode")]
    public bool TestMode { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("balance")]
    public long Balance { get; set; }

    [JsonPropertyName("variables")]
    public JsonElement? Variables { get; set; }

    [JsonPropertyName("operations")]
    public List<QuickpayOperation>? Operations { get; set; }
}
