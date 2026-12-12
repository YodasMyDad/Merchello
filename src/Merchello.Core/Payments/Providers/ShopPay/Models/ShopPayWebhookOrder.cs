using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.ShopPay.Models;

/// <summary>
/// Shopify order webhook payload (orders/paid, orders/cancelled).
/// </summary>
internal sealed class ShopPayWebhookOrder
{
    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("admin_graphql_api_id")]
    public string? AdminGraphqlApiId { get; init; }

    [JsonPropertyName("checkout_token")]
    public string? CheckoutToken { get; init; }

    [JsonPropertyName("source_identifier")]
    public string? SourceIdentifier { get; init; }

    [JsonPropertyName("total_price")]
    public string? TotalPrice { get; init; }

    [JsonPropertyName("current_total_price")]
    public string? CurrentTotalPrice { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("presentment_currency")]
    public string? PresentmentCurrency { get; init; }

    [JsonPropertyName("total_price_set")]
    public ShopPayWebhookMoneySet? TotalPriceSet { get; init; }

    [JsonPropertyName("note_attributes")]
    public List<ShopPayNoteAttribute>? NoteAttributes { get; init; }

    [JsonPropertyName("test")]
    public bool Test { get; init; }
}
