using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Protocol;

public class McpToolRegistry(IEnumerable<IMcpTool> tools) : IMcpToolRegistry
{
    private readonly IReadOnlyList<IMcpTool> _allTools = tools
        .OrderBy(t => t.Name, StringComparer.Ordinal)
        .ToList();

    private readonly Dictionary<string, IMcpTool> _byName = tools
        .ToDictionary(t => t.Name, StringComparer.Ordinal);

    public IReadOnlyList<IMcpTool> GetAllTools() => _allTools;

    public IReadOnlyList<IMcpTool> GetAuthorizedTools(AuthenticatedMcpContext auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        return _allTools.Where(t => IsAuthorized(t, auth, out _)).ToList();
    }

    public bool TryGetAuthorizedTool(
        string name,
        AuthenticatedMcpContext auth,
        out IMcpTool? tool,
        out string? denialReason)
    {
        tool = null;
        denialReason = null;

        if (string.IsNullOrWhiteSpace(name) || !_byName.TryGetValue(name.Trim(), out var candidate))
        {
            denialReason = $"Unknown tool '{name}'.";
            return false;
        }

        if (!IsAuthorized(candidate, auth, out denialReason))
        {
            return false;
        }

        tool = candidate;
        return true;
    }

    private static bool IsAuthorized(IMcpTool tool, AuthenticatedMcpContext auth, out string? denialReason)
    {
        denialReason = null;

        if (tool.IsStageTool && !auth.AllowWriteProposals)
        {
            denialReason = "AI write proposals are disabled in store MCP settings.";
            return false;
        }

        if (!auth.HasScope(tool.RequiredScope))
        {
            denialReason = $"Missing required MCP scope '{tool.RequiredScope}'.";
            return false;
        }

        if (tool.RequiredPermissions.Count > 0)
        {
            var hasPermission = tool.MatchAnyPermission
                ? tool.RequiredPermissions.Any(auth.HasPermission)
                : tool.RequiredPermissions.All(auth.HasPermission);

            if (!hasPermission)
            {
                denialReason = "Authorizing Umbraco user lacks required Merchello permission(s) for this tool.";
                return false;
            }
        }

        if (auth.ToolFilter != null && !auth.ToolFilter.Matches(tool, out denialReason))
        {
            return false;
        }

        return true;
    }
}
