using System.Text.Json.Serialization;

namespace Merchello.Core.Shipping.Providers.DHL.Models;

/// <summary>
/// Individual component inside a DHL Express MyDHL API <c>totalPriceBreakdown</c>
/// (e.g., <c>SPRQT</c> base quote, <c>STTXA</c> total tax, <c>STDIS</c> discount).
/// </summary>
public class DhlPriceBreakdownItem
{
    [JsonPropertyName("typeCode")]
    public string? TypeCode { get; set; }

    [JsonPropertyName("price")]
    public decimal Price { get; set; }
}
