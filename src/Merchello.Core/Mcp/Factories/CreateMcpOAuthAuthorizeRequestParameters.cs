namespace Merchello.Core.Mcp.Factories;

public class CreateMcpOAuthAuthorizeRequestParameters
{
    public required string ClientId { get; init; }

    public required string ClientName { get; init; }

    public required string RedirectUri { get; init; }

    public required string CodeChallenge { get; init; }

    public string CodeChallengeMethod { get; init; } = "S256";

    public string? State { get; init; }

    public required string RequestedScopesJson { get; init; }

    public bool IncludeWriteProposals { get; init; }

    public required DateTime ExpiresAtUtc { get; init; }
}
