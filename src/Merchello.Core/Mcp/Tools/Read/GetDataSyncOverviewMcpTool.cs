using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetDataSyncOverviewMcpTool(IDataSyncService dataSyncService) : IMcpTool
{
    public string Name => "get_datasync_overview";
    public string Description => "Gets store migration / DataSync overview including active sessions, recent runs, and entity counts.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["fileName", "inputFileName", "outputFileName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var overview = await dataSyncService.GetOverviewAsync(ct);
        return McpToolResult.Ok(overview);
    }
}
