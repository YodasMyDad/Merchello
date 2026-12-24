using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListDataSyncRunsMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "list_datasync_runs";
    public string Description => "Lists recent DataSync import/export runs with status and item counts.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"entityType":{"type":"string","enum":["Products","Inventory","Customers","Orders"]},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":25,"default":15}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["inputFileName", "outputFileName", "stageMessage", "errorMessage"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        DataSyncEntityType? entityType = null;
        var entityStr = McpToolJsonHelper.GetOptionalString(arguments, "entityType");
        if (!string.IsNullOrWhiteSpace(entityStr) && Enum.TryParse<DataSyncEntityType>(entityStr, true, out var parsed))
        {
            if (!GetDataSyncSessionMcpTool.CanReadEntityType(parsed, context))
            {
                return McpToolResult.Error("forbidden", $"Insufficient permissions to query DataSync runs for '{parsed}'.");
            }

            entityType = parsed;
        }

        var runs = await dataSyncService.GetRunsAsync(new DataSyncRunQueryParameters
        {
            EntityType = entityType,
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 100),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 15, 1, 25)
        }, ct);

        var filtered = runs.Items.Where(r => GetDataSyncSessionMcpTool.CanReadEntityType(r.EntityType, context)).ToList();
        return McpToolResult.Ok(new
        {
            page = runs.PageIndex,
            totalItems = filtered.Count,
            items = filtered
        });
    }
}
