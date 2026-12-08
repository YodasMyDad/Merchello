using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListHealthChecksMcpTool(IHealthCheckService healthCheckService) : IMcpTool
{
    public string Name => "list_health_checks";
    public string Description => "Lists all registered Merchello store health checks available for Go-Live and catalog audits.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var checks = await healthCheckService.GetAvailableChecksAsync(ct);
        return McpToolResult.Ok(new { checks });
    }
}
