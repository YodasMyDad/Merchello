namespace Merchello.Core.Mcp.Factories;

public class CreateMcpOAuthGrantParameters
{
    public required string ClientId { get; init; }

    public required string ClientName { get; init; }

    public required Guid UserKey { get; init; }

    public required string UserName { get; init; }

    public required string ScopesJson { get; init; }

    public required string AccessTokenPrefix { get; init; }

    public required string AccessTokenHash { get; init; }

    public required DateTime AccessTokenExpiresAtUtc { get; init; }

    public required string RefreshTokenHash { get; init; }

    public required DateTime RefreshTokenExpiresAtUtc { get; init; }

    public int RateLimitPerMinute { get; init; } = 60;
}
