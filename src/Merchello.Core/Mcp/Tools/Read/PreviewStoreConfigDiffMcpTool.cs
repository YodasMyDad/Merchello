using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class PreviewStoreConfigDiffMcpTool(IStoreConfigSyncService configSyncService) : IMcpTool
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public string Name => "preview_store_config_diff";
    public string Description => "Runs a strictly dry-run Config Sync diff comparing a StoreConfigSnapshotDto JSON payload against the active store without applying any changes. 'errors' lists every reason why an import would be refused.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["snapshot"],"properties":{"snapshot":{"type":"object","description":"StoreConfigSnapshotDto JSON exported from another Merchello store or git/uSync."},"includeStoreSettings":{"type":"boolean","default":true},"includeTaxGroups":{"type":"boolean","default":true},"includeMarkets":{"type":"boolean","default":true},"includeCustomOrderStatuses":{"type":"boolean","default":true},"includeDocumentTemplates":{"type":"boolean","default":true},"includeEmailTemplates":{"type":"boolean","default":true},"includeReturnReasons":{"type":"boolean","default":true}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "displayName", "entityKey", "summary", "warnings", "errors", "entity", "field", "oldValue", "newValue"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty("snapshot", out var snapshotEl) ||
            snapshotEl.ValueKind != JsonValueKind.Object)
        {
            return McpToolResult.Error("invalid_params", "snapshot object is required.");
        }

        StoreConfigSnapshotDto? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<StoreConfigSnapshotDto>(snapshotEl.GetRawText(), JsonOptions);
        }
        catch (JsonException ex)
        {
            return McpToolResult.Error("invalid_params", $"Invalid snapshot JSON: {ex.Message}");
        }

        if (snapshot == null)
        {
            return McpToolResult.Error("invalid_params", "snapshot could not be parsed.");
        }

        var diff = await configSyncService.PreviewDiffAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = snapshot,
            DryRun = true,
            IncludeStoreSettings = McpToolJsonHelper.GetOptionalBool(arguments, "includeStoreSettings") ?? true,
            IncludeTaxGroups = McpToolJsonHelper.GetOptionalBool(arguments, "includeTaxGroups") ?? true,
            IncludeMarkets = McpToolJsonHelper.GetOptionalBool(arguments, "includeMarkets") ?? true,
            IncludeCustomOrderStatuses = McpToolJsonHelper.GetOptionalBool(arguments, "includeCustomOrderStatuses") ?? true,
            IncludeDocumentTemplates = McpToolJsonHelper.GetOptionalBool(arguments, "includeDocumentTemplates") ?? true,
            IncludeEmailTemplates = McpToolJsonHelper.GetOptionalBool(arguments, "includeEmailTemplates") ?? true,
            IncludeReturnReasons = McpToolJsonHelper.GetOptionalBool(arguments, "includeReturnReasons") ?? true
        }, ct);

        return McpToolResult.Ok(diff);
    }
}
