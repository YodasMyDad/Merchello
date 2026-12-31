using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

/// <summary>
/// Response of every Payments API call, including the 3DS steps and the capture, void and refund actions.
/// </summary>
internal class WorldPayPaymentResponse
{
    [JsonPropertyName("outcome")]
    public string? Outcome { get; set; }

    [JsonPropertyName("transactionReference")]
    public string? TransactionReference { get; set; }

    [JsonPropertyName("paymentId")]
    public string? PaymentId { get; set; }

    [JsonPropertyName("commandId")]
    public string? CommandId { get; set; }

    [JsonPropertyName("refusalCode")]
    public string? RefusalCode { get; set; }

    [JsonPropertyName("refusalDescription")]
    public string? RefusalDescription { get; set; }

    [JsonPropertyName("deviceDataCollection")]
    public WorldPayDeviceDataCollection? DeviceDataCollection { get; set; }

    [JsonPropertyName("challenge")]
    public WorldPayChallenge? Challenge { get; set; }

    [JsonPropertyName("_links")]
    public WorldPayLinks? Links { get; set; }

    [JsonPropertyName("_actions")]
    public Dictionary<string, WorldPayLink>? Actions { get; set; }
}
