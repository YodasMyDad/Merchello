using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos.Catalog;

/// <summary>
/// Price range filter in minor units per UCP v2026-08-25 price_filter.json.
/// </summary>
public class UcpCatalogPriceFilterDto
{
    [JsonPropertyName("min")]
    public long? Min { get; set; }

    [JsonPropertyName("max")]
    public long? Max { get; set; }
}
