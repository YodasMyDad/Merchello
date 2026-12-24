using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.WorldPay.Models;

/// <summary>
/// One payment as the Payment Queries API reports it.
/// </summary>
internal class WorldPayQueriedPayment
{
    [JsonPropertyName("paymentId")]
    public string? PaymentId { get; set; }

    [JsonPropertyName("transactionReference")]
    public string? TransactionReference { get; set; }

    [JsonPropertyName("lastEvent")]
    public string? LastEvent { get; set; }

    [JsonPropertyName("value")]
    public WorldPayValue? Value { get; set; }

    [JsonPropertyName("_actions")]
    public Dictionary<string, WorldPayLink>? Actions { get; set; }

    /// <summary>
    /// What the documented examples have in place of <see cref="Actions"/>. The entry "curies" is a list, not a link.
    /// </summary>
    [JsonPropertyName("_links")]
    public Dictionary<string, JsonElement>? Links { get; set; }
}
