using System.Text.Json.Serialization;

namespace Merchello.Core.Protocols.UCP.Models;

/// <summary>
/// Capability entry inside API response <c>ucp.capabilities</c> map per UCP v2026-08-25 capability.json#/$defs/response_schema.
/// </summary>
public record UcpResponseCapability
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }

    [JsonPropertyName("config")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Config { get; init; }
}
