using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetStoreSettingsMcpTool(IMerchelloStoreSettingsService storeSettingsService) : IMcpTool
{
    public string Name => "get_store_settings";
    public string Description => "Reads the merchant store configuration (identity, currency, shipping country, tax display, checkout branding, email sender/theme, policies, abandoned checkout, invoice reminders, UCP, and MCP toggles). Never returns secrets.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["name", "address", "termsContent", "privacyContent", "checkboxText", "defaultFromName"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var config = await storeSettingsService.GetStoreConfigurationAsync(ct);
        return McpToolResult.Ok(config);
    }
}
