using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos.Catalog;

/// <summary>
/// Request payload for POST /api/v1/catalog/search per UCP v2026-08-25 catalog_search.json.
/// </summary>
public class UcpCatalogSearchRequestDto
{
    [JsonPropertyName("query")]
    public string? Query { get; set; }

    [JsonPropertyName("context")]
    public UcpCartContextDto? Context { get; set; }

    [JsonPropertyName("signals")]
    public UcpCartSignalsDto? Signals { get; set; }

    [JsonPropertyName("attribution")]
    public JsonElement? Attribution { get; set; }

    [JsonPropertyName("filters")]
    public UcpCatalogSearchFiltersDto? Filters { get; set; }

    [JsonPropertyName("pagination")]
    public UcpCatalogPaginationRequestDto? Pagination { get; set; }
}
