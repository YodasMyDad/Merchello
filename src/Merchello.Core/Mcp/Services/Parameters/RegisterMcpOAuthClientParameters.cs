namespace Merchello.Core.Mcp.Services.Parameters;

public class RegisterMcpOAuthClientParameters
{
    public required string ClientName { get; init; }

    public required IReadOnlyList<string> RedirectUris { get; init; }

    public string? TokenEndpointAuthMethod { get; init; }

    public string? ClientIpAddress { get; init; }
}
