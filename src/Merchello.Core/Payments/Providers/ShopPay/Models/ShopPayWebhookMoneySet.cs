using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.ShopPay.Models;

/// <summary>
/// Represents paired shop and presentment money amounts on a Shopify order webhook payload.
/// </summary>
internal sealed class ShopPayWebhookMoneySet
{
    [JsonPropertyName("presentment_money")]
    public ShopPayWebhookMoney? PresentmentMoney { get; init; }

    [JsonPropertyName("shop_money")]
    public ShopPayWebhookMoney? ShopMoney { get; init; }
}
