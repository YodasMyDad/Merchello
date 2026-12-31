using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDataSyncSessionGridMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "get_datasync_session_grid";
    public string Description => "Inspects paged rows (max 50/page) of a DataSync session filtered by all, errors, warnings, or valid. All CSV cell contents are wrapped as untrusted data.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["sessionId"],"properties":{"sessionId":{"type":"string","format":"uuid"},"filter":{"type":"string","enum":["all","errors","warnings","valid"],"default":"errors"},"search":{"type":"string"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":50,"default":25}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["message", "value", "rawValue"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var sessionId = McpToolJsonHelper.GetOptionalGuid(arguments, "sessionId");
        if (!sessionId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid sessionId UUID is required.");
        }

        var session = await dataSyncService.GetSessionAsync(sessionId.Value, ct);
        if (session == null)
        {
            return McpToolResult.Error("not_found", $"DataSync session '{sessionId}' was not found.");
        }

        if (!GetDataSyncSessionMcpTool.CanReadEntityType(session.EntityType, context))
        {
            return McpToolResult.Error("forbidden", $"Insufficient permissions to read DataSync session of entity type '{session.EntityType}'.");
        }

        var filter = (McpToolJsonHelper.GetOptionalString(arguments, "filter") ?? "errors").ToLowerInvariant();
        if (filter is not ("all" or "errors" or "warnings" or "valid"))
        {
            filter = "all";
        }

        var grid = await dataSyncService.GetSessionGridPageAsync(new DataSyncGridQueryParameters
        {
            SessionId = sessionId.Value,
            Filter = filter,
            Search = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 25, 1, 50)
        }, ct);

        if (grid == null)
        {
            return McpToolResult.Error("not_found", $"DataSync session grid '{sessionId}' was not found.");
        }

        // Explicitly wrap every arbitrary CSV cell dictionary value in <untrusted> tags
        var safeRows = grid.Items.Select(r => new
        {
            r.RowNumber,
            entityKey = McpUntrustedWrapper.WrapText(r.EntityKey),
            r.Status,
            values = r.Values.ToDictionary(
                kvp => kvp.Key,
                kvp => McpUntrustedWrapper.WrapText(kvp.Value)),
            cellIssues = r.CellIssues.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.Select(i => new
                {
                    severity = i.Severity.ToString(),
                    i.Code,
                    i.Field,
                    message = McpUntrustedWrapper.WrapText(i.Message)
                }).ToList())
        }).ToList();

        return McpToolResult.Ok(new
        {
            sessionId = sessionId.Value,
            grid.Page,
            grid.PageSize,
            grid.TotalItems,
            grid.TotalPages,
            grid.Columns,
            rows = safeRows
        });
    }
}
