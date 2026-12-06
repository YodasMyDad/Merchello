using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos.Catalog;

/// <summary>
/// Cursor pagination parameters per UCP v2026-08-25 pagination.json#/$defs/request.
/// </summary>
public class UcpCatalogPaginationRequestDto
{
    [JsonPropertyName("cursor")]
    public string? Cursor { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }
}
