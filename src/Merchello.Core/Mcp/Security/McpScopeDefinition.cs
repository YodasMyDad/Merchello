namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Metadata describing an MCP OAuth/API-key scope and its required Umbraco RBAC permissions.
/// </summary>
public sealed record McpScopeDefinition(
    string Name,
    string Description,
    bool IsWriteScope,
    IReadOnlyList<string> RequiredPermissions,
    bool MatchAnyPermission = false);
