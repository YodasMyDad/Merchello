using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Reporting.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDashboardStatsMcpTool(IReportingService reportingService) : IMcpTool
{
    public string Name => "get_dashboard_stats";
    public string Description => "Gets store dashboard KPIs (monthly sales, order count, average order value, today's order statistics).";
    public string RequiredScope => McpScopes.AnalyticsRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Reports.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var dashboard = await reportingService.GetDashboardStatsAsync(ct);
        var today = await reportingService.GetOrderStatsAsync(ct);
        return McpToolResult.Ok(new { dashboard, today });
    }
}
