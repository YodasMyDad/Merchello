using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.ShopPay.Models;

/// <summary>
/// JSON serialization options for Shopify GraphQL APIs and webhooks.
/// </summary>
internal static class ShopPayJsonOptions
{
    public static JsonSerializerOptions GraphQl { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static JsonSerializerOptions Webhook { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
