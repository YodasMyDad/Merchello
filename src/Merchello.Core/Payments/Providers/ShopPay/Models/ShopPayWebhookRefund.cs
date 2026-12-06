using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.ShopPay.Models;

/// <summary>
/// Shopify refund webhook payload (refunds/create).
/// </summary>
internal sealed class ShopPayWebhookRefund
{
    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("order_id")]
    public JsonElement? OrderId { get; init; }

    [JsonPropertyName("checkout_token")]
    public string? CheckoutToken { get; init; }

    [JsonPropertyName("source_identifier")]
    public string? SourceIdentifier { get; init; }

    [JsonPropertyName("amount")]
    public string? Amount { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("note_attributes")]
    public List<ShopPayNoteAttribute>? NoteAttributes { get; init; }

    [JsonPropertyName("transactions")]
    public List<ShopPayWebhookTransaction>? Transactions { get; init; }
}
