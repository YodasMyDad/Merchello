using System.Text.Json;

namespace Merchello.Core.Mcp.Protocol;

/// <summary>
/// Contract for a single MCP tool exposed over Streamable HTTP JSON-RPC.
/// </summary>
public interface IMcpTool
{
    string Name { get; }

    string Description { get; }

    string RequiredScope { get; }

    IReadOnlyList<string> RequiredPermissions { get; }

    bool MatchAnyPermission => false;

    bool IsStageTool { get; }

    string InputSchemaJson { get; }

    IReadOnlySet<string> UntrustedOutputKeys { get; }

    Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default);
}
