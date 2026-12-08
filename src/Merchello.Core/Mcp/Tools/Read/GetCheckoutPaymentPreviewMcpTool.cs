using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetCheckoutPaymentPreviewMcpTool(IPaymentProviderManager paymentProviderManager) : IMcpTool
{
    public string Name => "get_checkout_payment_preview";
    public string Description => "Previews active, standard, express, and hidden/deduplicated payment methods as customers will see them at checkout.";
    public string RequiredScope => McpScopes.ProvidersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read, MerchelloPermissions.Providers.Manage];
    public bool MatchAnyPermission => true;
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["displayName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var preview = await paymentProviderManager.GetCheckoutPreviewAsync(ct);
        return McpToolResult.Ok(preview);
    }
}
