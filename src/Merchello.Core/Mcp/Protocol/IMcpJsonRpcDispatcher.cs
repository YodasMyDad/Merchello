using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Protocol;

public interface IMcpJsonRpcDispatcher
{
    Task<McpDispatchResult> DispatchAsync(
        string rawJsonBody,
        AuthenticatedMcpContext auth,
        string baseUrl,
        string requestId,
        string? clientProtocolVersionHeader,
        CancellationToken ct = default);

    Task<McpSelfTestResultDto> RunSelfTestProbeAsync(
        IUser currentUser,
        string baseUrl,
        CancellationToken ct = default);
}
