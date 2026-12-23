using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

internal class WorldPayInstruction
{
    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("paymentInstrument")]
    public WorldPayPaymentInstrument? PaymentInstrument { get; set; }

    [JsonPropertyName("threeDS")]
    public WorldPayThreeDS? ThreeDS { get; set; }

    [JsonPropertyName("customer")]
    public WorldPayCustomer? Customer { get; set; }

    [JsonPropertyName("narrative")]
    public WorldPayNarrative? Narrative { get; set; }

    [JsonPropertyName("value")]
    public WorldPayValue? Value { get; set; }

    [JsonPropertyName("settlement")]
    public WorldPaySettlement? Settlement { get; set; }
}
