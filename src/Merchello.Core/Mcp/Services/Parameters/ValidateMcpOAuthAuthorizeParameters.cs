namespace Merchello.Core.Mcp.Services.Parameters;

public class ValidateMcpOAuthAuthorizeParameters
{
    public required string ClientId { get; init; }

    public required string RedirectUri { get; init; }

    public required string ResponseType { get; init; }

    public required string CodeChallenge { get; init; }

    public required string CodeChallengeMethod { get; init; }

    public string? Scope { get; init; }

    public string? State { get; init; }
}
