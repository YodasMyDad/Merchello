using System.Text.Json.Serialization;

namespace Merchello.Core.Mcp.Dtos;

public class McpOAuthErrorDto
{
    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    [JsonPropertyName("error_description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorDescription { get; set; }
}
