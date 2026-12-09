using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.UPS.Models;

/// <summary>
/// Commercial invoice line total required by UPS Rating API for international Time-in-Transit requests.
/// </summary>
public class UpsInvoiceLineTotal
{
    [JsonPropertyName("CurrencyCode")]
    public string CurrencyCode { get; set; } = null!;

    [JsonPropertyName("MonetaryValue")]
    public string MonetaryValue { get; set; } = null!;
}
