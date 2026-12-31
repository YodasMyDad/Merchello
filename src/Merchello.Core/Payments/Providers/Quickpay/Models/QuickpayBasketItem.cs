using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Quickpay.Models;

/// <summary>
/// Basket line on POST /payments (required for Klarna Payments).
/// </summary>
internal sealed class QuickpayBasketItem
{
    [JsonPropertyName("qty")]
    public required int Quantity { get; set; }

    [JsonPropertyName("item_no")]
    public required string ItemNumber { get; set; }

    [JsonPropertyName("item_name")]
    public required string ItemName { get; set; }

    /// <summary>
    /// Price per unit in minor units, including VAT.
    /// </summary>
    [JsonPropertyName("item_price")]
    public required long ItemPrice { get; set; }

    /// <summary>
    /// VAT rate as a fraction (0.25 = 25%).
    /// </summary>
    [JsonPropertyName("vat_rate")]
    public required decimal VatRate { get; set; }
}
