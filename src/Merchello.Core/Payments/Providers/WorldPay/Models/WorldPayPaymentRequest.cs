using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

/// <summary>
/// Body of <c>POST /api/payments</c>.
/// </summary>
internal class WorldPayPaymentRequest
{
    [JsonPropertyName("transactionReference")]
    public string? TransactionReference { get; set; }

    [JsonPropertyName("orderReference")]
    public string? OrderReference { get; set; }

    [JsonPropertyName("merchant")]
    public WorldPayMerchant? Merchant { get; set; }

    [JsonPropertyName("instruction")]
    public WorldPayInstruction? Instruction { get; set; }

    [JsonPropertyName("channel")]
    public string? Channel { get; set; }
}
