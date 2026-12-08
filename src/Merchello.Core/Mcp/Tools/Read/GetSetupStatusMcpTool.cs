using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetSetupStatusMcpTool(IStoreSetupService storeSetupService) : IMcpTool
{
    public string Name => "get_setup_status";
    public string Description => "Gets the store onboarding status, Getting Started checklist progress, store mode, and missing setup steps.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["storeName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var status = await storeSetupService.GetSetupStatusAsync(ct);
        return McpToolResult.Ok(status);
    }
}
