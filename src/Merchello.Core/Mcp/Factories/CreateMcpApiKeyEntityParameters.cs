namespace Merchello.Core.Mcp.Factories;

public class CreateMcpApiKeyEntityParameters
{
    public required string Name { get; init; }

    public required string KeyPrefix { get; init; }

    public required string KeyHash { get; init; }

    public required Guid UserKey { get; init; }

    public required string UserName { get; init; }

    public required string ScopesJson { get; init; }

    public int RateLimitPerMinute { get; init; } = 60;

    public DateTime? ExpiresAtUtc { get; init; }
}
