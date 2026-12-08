using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Single-use PKCE S256 OAuth 2.1 authorization code exchanged at <c>/merchello/oauth/token</c>.
/// </summary>
public class McpOAuthAuthorizationCode
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public string CodeHash { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public Guid UserKey { get; set; }

    public string UserName { get; set; } = string.Empty;

    public string RedirectUri { get; set; } = string.Empty;

    public string CodeChallenge { get; set; } = string.Empty;

    public string CodeChallengeMethod { get; set; } = "S256";

    public string ScopesJson { get; set; } = "[]";

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
