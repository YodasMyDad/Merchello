namespace Merchello.Core.Mcp.Dtos;

public class CreateMcpApiKeyDto
{
    public string Name { get; set; } = string.Empty;

    public List<string> Scopes { get; set; } = [];

    public int? RateLimitPerMinute { get; set; }

    public int? ExpiresInDays { get; set; }
}
