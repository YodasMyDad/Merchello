using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Services.Interfaces;

public interface IMcpRequestAuthenticator
{
    Task<McpAuthenticationOutcome> AuthenticateAsync(
        string? authorizationHeader,
        string? clientIpAddress,
        CancellationToken ct = default);
}
