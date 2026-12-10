using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ExportStoreConfigMcpTool(IStoreConfigSyncService configSyncService) : IMcpTool
{
    public string Name => "export_store_config";
    public string Description => "Exports a deterministic, zero-PII, zero-secret JSON snapshot of the active store's configuration (store settings, tax groups, markets, custom order statuses, document templates, and email templates) with SHA-256 checksum for Git/uSync/Deploy workflows.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        [
            "name",
            "displayName",
            "description",
            "subject",
            "body",
            "subjectExpression",
            "templateContent",
            "toExpression",
            "ccExpression",
            "bccExpression",
            "fromExpression",
            "replyToExpression"
        ],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var snapshot = await configSyncService.ExportAsync(ct);
        return McpToolResult.Ok(snapshot);
    }
}
