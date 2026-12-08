using Merchello.Core.Mcp.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Factories;

public class McpOAuthClientFactory
{
    public McpOAuthClient Create(CreateMcpOAuthClientParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        return new McpOAuthClient
        {
            Id = GuidExtensions.NewSequentialGuid,
            ClientId = parameters.ClientId,
            ClientSecretHash = parameters.ClientSecretHash,
            ClientName = parameters.ClientName,
            RedirectUrisJson = parameters.RedirectUrisJson,
            TokenEndpointAuthMethod = parameters.TokenEndpointAuthMethod,
            RegisteredIpHash = parameters.RegisteredIpHash,
            DateCreatedUtc = DateTime.UtcNow
        };
    }
}
