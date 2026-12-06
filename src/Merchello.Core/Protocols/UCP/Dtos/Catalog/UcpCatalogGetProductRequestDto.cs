using System.Text.Json;
using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos.Catalog;

/// <summary>
/// Request payload for POST /api/v1/catalog/product per UCP v2026-08-25 catalog_lookup.json#/$defs/get_product_request.
/// </summary>
public class UcpCatalogGetProductRequestDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("selected")]
    public List<UcpCatalogSelectedOptionDto>? Selected { get; set; }

    [JsonPropertyName("preferences")]
    public List<string>? Preferences { get; set; }

    [JsonPropertyName("filters")]
    public UcpCatalogSearchFiltersDto? Filters { get; set; }

    [JsonPropertyName("context")]
    public UcpCartContextDto? Context { get; set; }

    [JsonPropertyName("signals")]
    public UcpCartSignalsDto? Signals { get; set; }

    [JsonPropertyName("attribution")]
    public JsonElement? Attribution { get; set; }
}
