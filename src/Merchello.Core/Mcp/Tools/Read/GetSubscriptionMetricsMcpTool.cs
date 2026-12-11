using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Subscriptions.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetSubscriptionMetricsMcpTool(ISubscriptionService subscriptionService) : IMcpTool
{
    public string Name => "get_subscription_metrics";
    public string Description => "Gets recurring subscription health metrics including active, trialing, past-due, paused, and cancelled counts plus Monthly Recurring Revenue (MRR) in store currency.";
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
        var metrics = await subscriptionService.GetMetricsAsync(ct);
        return McpToolResult.Ok(metrics);
    }
}
