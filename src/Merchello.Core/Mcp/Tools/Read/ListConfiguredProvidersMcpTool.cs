using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListConfiguredProvidersMcpTool(IMcpProviderInspectorService inspectorService) : IMcpTool
{
    public string Name => "list_configured_providers";
    public string Description => "Lists configured providers across payment, shipping, tax, fulfilment, exchange-rate, address-lookup, and search families. All sensitive API keys and secrets are strictly masked.";
    public string RequiredScope => McpScopes.ProvidersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read, MerchelloPermissions.Providers.Manage];
    public bool MatchAnyPermission => true;
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"category":{"type":"string","enum":["all","payment","shipping","tax","fulfilment","exchange-rate","address-lookup","search"],"default":"all"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["displayName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var category = McpProviderInspectorService.NormalizeCategory(McpToolJsonHelper.GetOptionalString(arguments, "category"));
        if (McpToolArgumentValidator.ValidateChoice(this, "category", category) is { } invalidCategory)
        {
            return invalidCategory;
        }

        var result = await inspectorService.ListConfiguredProvidersAsync(category, ct);
        return McpToolResult.Ok(result);
    }
}
