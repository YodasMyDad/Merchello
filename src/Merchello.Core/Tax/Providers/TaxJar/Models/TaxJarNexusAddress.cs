using System.Text.Json.Serialization;

namespace Merchello.Core.Tax.Providers.TaxJar.Models;

/// <summary>
/// Nexus address entry for TaxJar API v2 <c>POST /v2/taxes</c>.
/// </summary>
public class TaxJarNexusAddress
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("country")]
    public required string Country { get; init; }

    [JsonPropertyName("zip")]
    public string? Zip { get; init; }

    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonPropertyName("city")]
    public string? City { get; init; }

    [JsonPropertyName("street")]
    public string? Street { get; init; }
}
