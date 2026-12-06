using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos.Catalog;

/// <summary>
/// Option selection for interactive variant narrowing per UCP v2026-08-25 selected_option.json.
/// </summary>
public class UcpCatalogSelectedOptionDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }
}
