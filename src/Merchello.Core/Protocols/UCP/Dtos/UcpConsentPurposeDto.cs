using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Per-purpose buyer consent decision per UCP v2026-08-25 buyer_consent.json.
/// </summary>
public class UcpConsentPurposeDto
{
    [JsonPropertyName("granted")]
    public bool Granted { get; set; }

    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("segments")]
    public Dictionary<string, UcpConsentSegmentDto>? Segments { get; set; }
}
