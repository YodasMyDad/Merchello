namespace Merchello.Core.Mcp.Dtos;

public class McpOAuthGrantDto
{
    public Guid Id { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public string ClientName { get; set; } = string.Empty;

    public Guid UserKey { get; set; }

    public string UserName { get; set; } = string.Empty;

    public List<string> Scopes { get; set; } = [];

    public string AccessTokenPrefix { get; set; } = string.Empty;

    public DateTime AccessTokenExpiresAtUtc { get; set; }

    public DateTime RefreshTokenExpiresAtUtc { get; set; }

    public int RateLimitPerMinute { get; set; }

    public DateTime? LastUsedAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public string? RevokedReason { get; set; }

    public bool IsActive { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
