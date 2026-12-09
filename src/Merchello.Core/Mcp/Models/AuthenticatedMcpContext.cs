using Merchello.Core.Mcp.Protocol;

namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Live-evaluated authentication and authorization context for an incoming MCP request.
/// Effective scopes and permissions are strictly the intersection of credential grants,
/// store settings, and the authorizing Umbraco user's live RBAC permissions.
/// </summary>
public sealed class AuthenticatedMcpContext
{
    public required string CredentialKind { get; init; }

    public required string CredentialId { get; init; }

    public required string CredentialPrefix { get; init; }

    public required Guid UserKey { get; init; }

    public required string UserName { get; init; }

    public required IReadOnlySet<string> GrantedScopes { get; init; }

    public required IReadOnlySet<string> EffectiveScopes { get; init; }

    public required IReadOnlySet<string> EffectivePermissions { get; init; }

    public required bool AllowWriteProposals { get; init; }

    public int RateLimitLimit { get; init; }

    public int RateLimitRemaining { get; init; }

    public long RateLimitResetUnixSeconds { get; init; }

    public string? ClientIpHash { get; init; }

    /// <summary>
    /// Optional per-request Umbraco-MCP-style mode, collection, slice, or read-only filter.
    /// </summary>
    public McpToolFilter? ToolFilter { get; init; }

    public AuthenticatedMcpContext WithToolFilter(McpToolFilter? filter) =>
        filter == null || filter.IsEmpty
            ? this
            : new AuthenticatedMcpContext
            {
                CredentialKind = CredentialKind,
                CredentialId = CredentialId,
                CredentialPrefix = CredentialPrefix,
                UserKey = UserKey,
                UserName = UserName,
                GrantedScopes = GrantedScopes,
                EffectiveScopes = EffectiveScopes,
                EffectivePermissions = EffectivePermissions,
                AllowWriteProposals = AllowWriteProposals,
                RateLimitLimit = RateLimitLimit,
                RateLimitRemaining = RateLimitRemaining,
                RateLimitResetUnixSeconds = RateLimitResetUnixSeconds,
                ClientIpHash = ClientIpHash,
                ToolFilter = filter
            };

    public bool HasScope(string scope) =>
        !string.IsNullOrWhiteSpace(scope) && EffectiveScopes.Contains(scope);

    public bool HasAnyScope(IEnumerable<string> scopes) =>
        scopes.Any(EffectiveScopes.Contains);

    public bool HasPermission(string permission) =>
        !string.IsNullOrWhiteSpace(permission) && EffectivePermissions.Contains(permission);

    public bool HasAllPermissions(IEnumerable<string> permissions) =>
        permissions.All(EffectivePermissions.Contains);
}
