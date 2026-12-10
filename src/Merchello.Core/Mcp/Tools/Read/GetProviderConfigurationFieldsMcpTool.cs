using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetProviderConfigurationFieldsMcpTool(IMcpProviderInspectorService inspectorService) : IMcpTool
{
    public string Name => "get_provider_configuration_fields";
    public string Description => "Returns configuration field metadata (key, label, type, required, isSensitive) and the computed store webhook URL for a provider. Sensitive fields cannot be sent via MCP; use stage_provider_handoff for payment/shipping/tax/fulfilment/exchange-rate/address-lookup providers, or configure search providers directly in Backoffice Search Settings.";
    public string RequiredScope => McpScopes.ProvidersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read, MerchelloPermissions.Providers.Manage];
    public bool MatchAnyPermission => true;
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["category","alias"],"properties":{"category":{"type":"string","enum":["payment","shipping","tax","fulfilment","exchange-rate","address-lookup","search"]},"alias":{"type":"string"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var category = McpToolJsonHelper.GetOptionalString(arguments, "category");
        var alias = McpToolJsonHelper.GetOptionalString(arguments, "alias");
        if (string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(alias))
        {
            return McpToolResult.Error("invalid_params", "Both category and alias are required.");
        }

        var (found, details, _, error) = await inspectorService.GetProviderFieldsAsync(category, alias, context.BaseUrl, ct);
        if (!found || details == null)
        {
            return McpToolResult.Error("not_found", error ?? "Provider not found.");
        }

        return McpToolResult.Ok(details);
    }
}
