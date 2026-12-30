using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Reporting.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetSalesAnalyticsMcpTool(IReportingService reportingService) : IMcpTool
{
    public string Name => "get_sales_analytics";
    public string Description => "Gets store sales analytics summary, breakdown (gross, discounts, returns, net, shipping, taxes, total, and the gift cards sold, which are not part of the sales), and daily sales time series for a date range.";
    public string RequiredScope => McpScopes.AnalyticsRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Reports.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"days":{"type":"integer","minimum":1,"maximum":365,"default":30},"startDateUtc":{"type":"string","format":"date-time"},"endDateUtc":{"type":"string","format":"date-time"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var days = McpToolJsonHelper.GetInt(arguments, "days", 30, 1, 365);
        var end = McpToolJsonHelper.GetOptionalDateTimeUtc(arguments, "endDateUtc") ?? DateTime.UtcNow;
        var start = McpToolJsonHelper.GetOptionalDateTimeUtc(arguments, "startDateUtc") ?? end.AddDays(-days);
        if (start > end)
        {
            (start, end) = (end, start);
        }

        var summary = await reportingService.GetAnalyticsSummaryAsync(start, end, ct);
        var breakdown = await reportingService.GetSalesBreakdownAsync(start, end, ct);
        var timeSeries = await reportingService.GetSalesTimeSeriesWithTotalsAsync(start, end, ct);

        return McpToolResult.Ok(new
        {
            startDateUtc = start,
            endDateUtc = end,
            summary,
            breakdown,
            timeSeries
        });
    }
}
