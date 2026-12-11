using System.Text.Json;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Protocol;

/// <summary>
/// Contract for a single MCP tool exposed over Streamable HTTP JSON-RPC.
/// </summary>
public interface IMcpTool
{
    string Name { get; }

    string Title => McpToolCatalogMetadata.DeriveTitle(Name);

    string Description { get; }

    string Collection => McpToolCatalogMetadata.DeriveCollection(Name, RequiredScope);

    string Slice => McpToolCatalogMetadata.DeriveSlice(Name, IsStageTool);

    string RequiredScope { get; }

    IReadOnlyList<string> RequiredPermissions { get; }

    bool MatchAnyPermission => false;

    bool IsStageTool { get; }

    bool ReadOnlyHint => !IsStageTool && !McpScopes.IsWriteScope(RequiredScope);

    bool IdempotentHint => !IsStageTool;

    bool OpenWorldHint => false;

    string InputSchemaJson { get; }

    IReadOnlySet<string> UntrustedOutputKeys { get; }

    Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default);
}
