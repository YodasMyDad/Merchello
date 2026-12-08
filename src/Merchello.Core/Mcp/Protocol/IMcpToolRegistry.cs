using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Protocol;

public interface IMcpToolRegistry
{
    IReadOnlyList<IMcpTool> GetAllTools();

    IReadOnlyList<IMcpTool> GetAuthorizedTools(AuthenticatedMcpContext auth);

    bool TryGetAuthorizedTool(
        string name,
        AuthenticatedMcpContext auth,
        out IMcpTool? tool,
        out string? denialReason);
}
