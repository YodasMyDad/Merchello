namespace Merchello.Core.Mcp.Factories;

public class CreateMcpOAuthAuthorizationCodeParameters
{
    public required string CodeHash { get; init; }

    public required string ClientId { get; init; }

    public required Guid UserKey { get; init; }

    public required string UserName { get; init; }

    public required string RedirectUri { get; init; }

    public required string CodeChallenge { get; init; }

    public string CodeChallengeMethod { get; init; } = "S256";

    public required string ScopesJson { get; init; }

    public required DateTime ExpiresAtUtc { get; init; }
}
