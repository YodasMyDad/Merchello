using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Short-lived opaque authorization request bridging cross-site OAuth redirects into
/// Umbraco's SameSite=Strict Backoffice consent experience.
/// </summary>
public class McpOAuthAuthorizeRequest
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public string ClientId { get; set; } = string.Empty;

    public string ClientName { get; set; } = string.Empty;

    public string RedirectUri { get; set; } = string.Empty;

    public string CodeChallenge { get; set; } = string.Empty;

    public string CodeChallengeMethod { get; set; } = "S256";

    public string? State { get; set; }

    public string RequestedScopesJson { get; set; } = "[]";

    public bool IncludeWriteProposals { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
