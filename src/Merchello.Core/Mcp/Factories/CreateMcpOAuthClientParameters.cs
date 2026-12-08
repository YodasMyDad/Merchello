namespace Merchello.Core.Mcp.Factories;

public class CreateMcpOAuthClientParameters
{
    public required string ClientId { get; init; }

    public string? ClientSecretHash { get; init; }

    public required string ClientName { get; init; }

    public required string RedirectUrisJson { get; init; }

    public string TokenEndpointAuthMethod { get; init; } = "none";

    public string? RegisteredIpHash { get; init; }
}
