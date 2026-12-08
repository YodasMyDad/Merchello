using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Mcp.Tools.Stage;

public class ApplyDataSyncAutoFixMcpTool(
    IDataSyncService dataSyncService,
    IMerchelloStoreSettingsService storeSettingsService,
    IMcpAuditService auditService,
    IOptionsMonitor<McpOptions> mcpOptions) : IMcpTool
{
    public string Name => "apply_datasync_autofix";

    public string Description =>
        "Applies a supported DataSync hygiene auto-fix code on an UNCOMMITTED Products/Inventory DataSyncSession (never commits live catalog data).";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["sessionId","autoFixCode"],"properties":{"sessionId":{"type":"string"},"autoFixCode":{"type":"string","description":"One of the autoFixCodes returned by stage_product_import or get_datasync_session."}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["message", "sampleMessage", "entityReference", "originalFileName"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var opts = mcpOptions.CurrentValue;
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var isCopilot = string.Equals(context.Auth.CredentialKind, "copilot", StringComparison.OrdinalIgnoreCase);
        if (!opts.AllowEnable || (!isCopilot && (!runtime.Mcp.Enabled || !runtime.Mcp.AllowWriteProposals)))
        {
            return McpToolResult.Error("mcp_disabled", "AI write proposals and import staging are currently disabled.");
        }

        var sessionId = McpToolJsonHelper.GetOptionalGuid(arguments, "sessionId");
        var autoFixCode = McpToolJsonHelper.GetOptionalString(arguments, "autoFixCode");
        if (!sessionId.HasValue || string.IsNullOrWhiteSpace(autoFixCode))
        {
            return McpToolResult.Error("invalid_params", "Both sessionId and autoFixCode are required.");
        }

        var existing = await dataSyncService.GetSessionAsync(sessionId.Value, ct);
        if (existing == null)
        {
            return McpToolResult.Error("not_found", $"DataSync session '{sessionId}' was not found.");
        }

        if (existing.EntityType != DataSyncEntityType.Products && existing.EntityType != DataSyncEntityType.Inventory)
        {
            return McpToolResult.Error("forbidden_entity_type", "Only Products and Inventory DataSync sessions can be auto-fixed via catalog:stage.");
        }

        if (existing.Status == DataSyncSessionStatus.Committed || existing.Status == DataSyncSessionStatus.Expired)
        {
            return McpToolResult.Error("session_immutable", $"DataSync session is '{existing.Status}' and can no longer be modified.");
        }

        var fixResult = await dataSyncService.ApplyAutoFixAsync(sessionId.Value, autoFixCode, ct);
        if (!fixResult.Success || fixResult.ResultObject == null)
        {
            var err = fixResult.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                ?? "Failed to apply DataSync auto-fix.";
            return McpToolResult.Error("datasync_autofix_failed", err);
        }

        var session = fixResult.ResultObject;
        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeActionProposal,
            EntityId = session.Id,
            EntityReference = $"DataSync:{session.EntityType}",
            Action = AuditAction.Updated,
            ActionDescription = "mcp.datasync.autofix_applied",
            UserId = context.Auth.UserKey,
            UserName = context.Auth.UserName,
            ExtendedData = new Dictionary<string, object>
            {
                ["sessionId"] = session.Id.ToString("D"),
                ["autoFixCode"] = autoFixCode,
                ["errorCount"] = session.Validation?.ErrorCount ?? 0
            }
        }, ct);

        return StageProductImportMcpTool.BuildSessionSummaryResult(session, context.BaseUrl);
    }
}
