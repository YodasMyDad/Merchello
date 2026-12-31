using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.TrueLayer.Models;

internal sealed class TrueLayerCreatePaymentRequest
{
    [JsonPropertyName("amount_in_minor")]
    public long AmountInMinor { get; set; }

    [JsonPropertyName("currency")]
    public required string Currency { get; set; }

    [JsonPropertyName("payment_method")]
    public required TrueLayerPaymentMethodRequest PaymentMethod { get; set; }

    [JsonPropertyName("user")]
    public required TrueLayerUserRequest User { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }
}
