using Merchello.Core.Mcp.Dtos;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Mcp.Services.Interfaces;

public interface IMcpOverviewService
{
    Task<McpOverviewDto> GetOverviewAsync(
        IUser? currentUser,
        string? requestScheme,
        string? requestHost,
        string? requestPathBase,
        CancellationToken ct = default);
}
