using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization;
using Merchello.Core.DataSync.Dtos;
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

public class PatchDataSyncSessionMcpTool(
    IDataSyncService dataSyncService,
    IMerchelloStoreSettingsService storeSettingsService,
    IMcpAuditService auditService,
    IOptionsMonitor<McpOptions> mcpOptions) : IMcpTool
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public string Name => "patch_datasync_session";

    public string Description =>
        "Patches individual cell values and/or column mappings on an UNCOMMITTED Products/Inventory DataSyncSession so validation errors can be resolved before the merchant clicks Commit in Backoffice.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["sessionId"],"properties":{"sessionId":{"type":"string"},"overrides":{"type":"array","description":"Cell value overrides (max 200 per call).","items":{"type":"object","required":["rowNumber","columnName"],"properties":{"rowNumber":{"type":"integer","minimum":1},"columnName":{"type":"string"},"value":{"type":"string"}}}},"columnMappings":{"type":"array","items":{"type":"object","required":["sourceHeader"],"properties":{"sourceHeader":{"type":"string"},"targetField":{"type":"string"}}}},"defaultWarehouseId":{"type":"string"},"defaultTaxGroupId":{"type":"string"}}}""";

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

        var rawArgs = arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText();
        if (McpOutputFilter.ContainsSecretPattern(rawArgs))
        {
            return McpToolResult.Error("secret_rejected", "Never pass API keys, passwords, or secrets into DataSync cell overrides.");
        }

        var sessionId = McpToolJsonHelper.GetOptionalGuid(arguments, "sessionId");
        if (!sessionId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid sessionId GUID is required.");
        }

        var session = await dataSyncService.GetSessionAsync(sessionId.Value, ct);
        if (session == null)
        {
            return McpToolResult.Error("not_found", $"DataSync session '{sessionId}' was not found.");
        }

        if (session.EntityType != DataSyncEntityType.Products && session.EntityType != DataSyncEntityType.Inventory)
        {
            return McpToolResult.Error("forbidden_entity_type", "Only Products and Inventory DataSync sessions can be patched via catalog:stage.");
        }

        if (session.Status == DataSyncSessionStatus.Committed || session.Status == DataSyncSessionStatus.Expired)
        {
            return McpToolResult.Error("session_immutable", $"DataSync session is '{session.Status}' and can no longer be patched.");
        }

        var hasMappingUpdate = arguments.TryGetProperty("columnMappings", out var mappingsEl) && mappingsEl.ValueKind == JsonValueKind.Array;
        var defaultWarehouseId = McpToolJsonHelper.GetOptionalGuid(arguments, "defaultWarehouseId");
        var defaultTaxGroupId = McpToolJsonHelper.GetOptionalGuid(arguments, "defaultTaxGroupId");
        var hasOverrides = arguments.TryGetProperty("overrides", out var overridesEl) && overridesEl.ValueKind == JsonValueKind.Array;

        if (!hasMappingUpdate && !hasOverrides && !defaultWarehouseId.HasValue && !defaultTaxGroupId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "Provide overrides, columnMappings, defaultWarehouseId, or defaultTaxGroupId.");
        }

        if (hasMappingUpdate || defaultWarehouseId.HasValue || defaultTaxGroupId.HasValue)
        {
            var updateDto = new UpdateDataSyncSessionDto();
            if (hasMappingUpdate)
            {
                updateDto.ColumnMappings = JsonSerializer.Deserialize<List<DataSyncColumnMappingDto>>(mappingsEl.GetRawText(), JsonOptions);
            }

            if (defaultWarehouseId.HasValue || defaultTaxGroupId.HasValue)
            {
                var options = session.Options ?? new DataSyncImportOptionsDto();
                if (defaultWarehouseId.HasValue) options.DefaultWarehouseId = defaultWarehouseId;
                if (defaultTaxGroupId.HasValue) options.DefaultTaxGroupId = defaultTaxGroupId;
                updateDto.Options = options;
            }

            var upd = await dataSyncService.UpdateSessionAsync(session.Id, updateDto, ct);
            if (!upd.Success || upd.ResultObject == null)
            {
                var err = upd.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                    ?? "Failed to update DataSync session mappings/options.";
                return McpToolResult.Error("datasync_update_failed", err);
            }

            session = upd.ResultObject;
        }

        var overrideCount = 0;
        if (hasOverrides)
        {
            var overrides = JsonSerializer.Deserialize<List<DataSyncCellOverrideDto>>(overridesEl.GetRawText(), JsonOptions) ?? [];
            if (overrides.Count > 200)
            {
                return McpToolResult.Error("override_cap_exceeded", "At most 200 cell overrides may be applied per call.");
            }

            if (overrides.Count > 0)
            {
                var patchResult = await dataSyncService.PatchSessionCellsAsync(
                    session.Id,
                    new PatchDataSyncCellsDto { Overrides = overrides },
                    ct);
                if (!patchResult.Success || patchResult.ResultObject == null)
                {
                    var err = patchResult.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                        ?? "Failed to patch DataSync cells.";
                    return McpToolResult.Error("datasync_patch_failed", err);
                }

                session = patchResult.ResultObject;
                overrideCount = overrides.Count;
            }
        }

        await auditService.RecordAsync(new RecordMcpAuditParameters
        {
            EntityType = McpAuditService.EntityTypeActionProposal,
            EntityId = session.Id,
            EntityReference = $"DataSync:{session.EntityType}",
            Action = AuditAction.Updated,
            ActionDescription = "mcp.datasync.patched",
            UserId = context.Auth.UserKey,
            UserName = context.Auth.UserName,
            ExtendedData = new Dictionary<string, object>
            {
                ["sessionId"] = session.Id.ToString("D"),
                ["overrideCount"] = overrideCount,
                ["errorCount"] = session.Validation?.ErrorCount ?? 0
            }
        }, ct);

        return StageProductImportMcpTool.BuildSessionSummaryResult(session, context.BaseUrl);
    }
}
