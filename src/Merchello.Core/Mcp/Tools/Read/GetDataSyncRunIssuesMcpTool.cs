using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDataSyncRunIssuesMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "get_datasync_run_issues";
    public string Description => "Gets paged validation or processing issues recorded for a DataSync run.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["runId"],"properties":{"runId":{"type":"string","format":"uuid"},"severity":{"type":"string","enum":["Error","Warning","Info"]},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":25}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["message", "itemIdentifier", "rawValue"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var runId = McpToolJsonHelper.GetOptionalGuid(arguments, "runId");
        if (!runId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid runId UUID is required.");
        }

        var run = await dataSyncService.GetRunAsync(runId.Value, ct);
        if (run == null)
        {
            return McpToolResult.Error("not_found", $"DataSync run '{runId}' was not found.");
        }

        if (!GetDataSyncSessionMcpTool.CanReadEntityType(run.EntityType, context))
        {
            return McpToolResult.Error("forbidden", $"Insufficient permissions to read issues for run '{runId}'.");
        }

        DataSyncIssueSeverity? severity = null;
        var sevStr = McpToolJsonHelper.GetOptionalString(arguments, "severity");
        if (!string.IsNullOrWhiteSpace(sevStr) && Enum.TryParse<DataSyncIssueSeverity>(sevStr, true, out var parsedSev))
        {
            severity = parsedSev;
        }

        var issues = await dataSyncService.GetRunIssuesAsync(new DataSyncIssueQueryParameters
        {
            RunId = runId.Value,
            Severity = severity,
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 25, 1, 50)
        }, ct);

        return McpToolResult.Ok(issues);
    }
}
