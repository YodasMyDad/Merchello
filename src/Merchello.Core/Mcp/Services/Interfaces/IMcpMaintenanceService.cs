using Merchello.Core.Mcp.Models;

namespace Merchello.Core.Mcp.Services.Interfaces;

public interface IMcpMaintenanceService
{
    Task<McpMaintenanceResult> RunCleanupAsync(CancellationToken ct = default);

    /// <summary>
    /// Replaces IP address hashes that an earlier version stored without a key. Returns the number of different values it
    /// replaced; zero means that none are left.
    /// </summary>
    Task<int> ReplaceUnkeyedIpHashesAsync(CancellationToken ct = default) => Task.FromResult(0);
}
