using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.UPS.Models;

/// <summary>
/// UPS customer classification for US origin shipments.
/// Valid codes: 00 = Shipper Number Rates, 01 = Daily Rates, 04 = Retail Rates, 05 = Regional Rates, 06 = General List Rates, 53 = Standard List Rates.
/// </summary>
public class UpsCustomerClassification
{
    [JsonPropertyName("Code")]
    public string Code { get; set; } = "00";

    [JsonPropertyName("Description")]
    public string? Description { get; set; }
}
