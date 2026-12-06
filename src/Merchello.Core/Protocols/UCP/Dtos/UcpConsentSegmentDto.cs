using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Dtos;

/// <summary>
/// Per-channel or per-program consent segment under a consent purpose per UCP v2026-08-25 buyer_consent.json.
/// </summary>
public class UcpConsentSegmentDto
{
    [JsonPropertyName("granted")]
    public bool Granted { get; set; }

    [JsonPropertyName("source")]
    public string? Source { get; set; }
}
