using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.ShopPay.Models;

/// <summary>
/// GraphQL request envelope sent to Shopify Storefront and Admin APIs.
/// </summary>
internal sealed class ShopPayGraphQlRequest
{
    [JsonPropertyName("query")]
    public required string Query { get; init; }

    [JsonPropertyName("variables")]
    public Dictionary<string, object?>? Variables { get; init; }
}
