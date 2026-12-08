using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Services.Interfaces;

public interface IMcpMaintenanceService
{
    Task<McpMaintenanceResult> RunCleanupAsync(CancellationToken ct = default);
}
