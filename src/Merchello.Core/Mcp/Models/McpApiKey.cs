using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Scoped MCP API key bound to an authorizing Umbraco Backoffice user for IDE/CLI connections.
/// Plaintext key is returned once on creation and never persisted.
/// </summary>
public class McpApiKey
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string KeyPrefix { get; set; } = string.Empty;

    public string KeyHash { get; set; } = string.Empty;

    public Guid UserKey { get; set; }

    public string UserName { get; set; } = string.Empty;

    public string ScopesJson { get; set; } = "[]";

    public int RateLimitPerMinute { get; set; } = 60;

    public DateTime? ExpiresAtUtc { get; set; }

    public DateTime? LastUsedAtUtc { get; set; }

    public string? LastUsedIpHash { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public Guid? RevokedByUserKey { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
