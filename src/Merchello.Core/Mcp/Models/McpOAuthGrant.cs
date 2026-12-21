using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Persisted OAuth 2.1 grant bound to an authorizing Umbraco Backoffice user,
/// supporting rotating refresh tokens with reuse detection.
/// </summary>
public class McpOAuthGrant
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public string ClientName { get; set; } = string.Empty;

    public Guid UserKey { get; set; }

    public string UserName { get; set; } = string.Empty;

    public string ScopesJson { get; set; } = "[]";

    public string AccessTokenPrefix { get; set; } = string.Empty;

    public string AccessTokenHash { get; set; } = string.Empty;

    public DateTime AccessTokenExpiresAtUtc { get; set; }

    public string RefreshTokenHash { get; set; } = string.Empty;

    public string? PreviousRefreshTokenHash { get; set; }

    public string? RotatedRefreshTokenHashesJson { get; set; }

    public DateTime RefreshTokenExpiresAtUtc { get; set; }

    public int RateLimitPerMinute { get; set; } = 60;

    public DateTime? LastUsedAtUtc { get; set; }

    public string? LastUsedIpHash { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public Guid? RevokedByUserKey { get; set; }

    public string? RevokedReason { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;
}
