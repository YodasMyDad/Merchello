using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos.Catalog;

/// <summary>
/// Search filter criteria per UCP v2026-08-25 search_filters.json.
/// </summary>
public class UcpCatalogSearchFiltersDto
{
    [JsonPropertyName("categories")]
    public List<string>? Categories { get; set; }

    [JsonPropertyName("price")]
    public UcpCatalogPriceFilterDto? Price { get; set; }
}
