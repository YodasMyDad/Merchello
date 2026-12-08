using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListDataSyncAdaptersMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "list_datasync_adapters";
    public string Description => "Lists available DataSync import source adapters (e.g. shopify-csv, merchello-csv, generic-csv).";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var adapters = dataSyncService.GetAdapters();
        return Task.FromResult(McpToolResult.Ok(new { adapters }));
    }
}
