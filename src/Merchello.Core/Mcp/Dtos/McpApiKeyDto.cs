namespace Merchello.Core.Mcp.Dtos;

public class McpApiKeyDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string KeyPrefix { get; set; } = string.Empty;

    public Guid UserKey { get; set; }

    public string UserName { get; set; } = string.Empty;

    public List<string> Scopes { get; set; } = [];

    public int RateLimitPerMinute { get; set; }

    public DateTime? ExpiresAtUtc { get; set; }

    public DateTime? LastUsedAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public bool IsActive { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
