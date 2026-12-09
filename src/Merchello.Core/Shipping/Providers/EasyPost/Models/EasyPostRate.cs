using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.EasyPost.Models;

/// <summary>
/// Carrier rate returned by EasyPost API v2 shipments or orders.
/// </summary>
public class EasyPostRate
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("carrier")]
    public string? Carrier { get; set; }

    [JsonPropertyName("carrier_account_id")]
    public string? CarrierAccountId { get; set; }

    [JsonPropertyName("service")]
    public string? Service { get; set; }

    [JsonPropertyName("rate")]
    public string? Rate { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("list_rate")]
    public string? ListRate { get; set; }

    [JsonPropertyName("list_currency")]
    public string? ListCurrency { get; set; }

    [JsonPropertyName("retail_rate")]
    public string? RetailRate { get; set; }

    [JsonPropertyName("retail_currency")]
    public string? RetailCurrency { get; set; }

    [JsonPropertyName("delivery_days")]
    public int? DeliveryDays { get; set; }

    [JsonPropertyName("est_delivery_days")]
    public int? EstDeliveryDays { get; set; }

    [JsonPropertyName("delivery_date")]
    public string? DeliveryDate { get; set; }

    [JsonPropertyName("delivery_date_guaranteed")]
    public bool? DeliveryDateGuaranteed { get; set; }
}
