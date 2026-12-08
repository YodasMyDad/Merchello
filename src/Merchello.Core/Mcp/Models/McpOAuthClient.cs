using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Dynamically registered OAuth 2.1 client (RFC 7591) authorized to initiate MCP consent flows.
/// </summary>
public class McpOAuthClient
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public string ClientId { get; set; } = string.Empty;

    public string? ClientSecretHash { get; set; }

    public string ClientName { get; set; } = string.Empty;

    public string RedirectUrisJson { get; set; } = "[]";

    public string TokenEndpointAuthMethod { get; set; } = "none";

    public string? RegisteredIpHash { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
