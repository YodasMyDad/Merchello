using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Protocol;

public sealed class McpToolExecutionContext
{
    public required AuthenticatedMcpContext Auth { get; init; }

    public required string BaseUrl { get; init; }

    public required string RequestId { get; init; }
}
