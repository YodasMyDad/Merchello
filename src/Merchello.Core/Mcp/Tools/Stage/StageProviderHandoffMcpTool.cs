using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageProviderHandoffMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_provider_handoff";

    public string Description =>
        "Stages non-sensitive provider settings (payment, shipping, tax, fulfilment, exchange-rate, or address-lookup) and generates a secure Backoffice handoff link where the merchant enters secret API keys/tokens directly. Hard-rejects any sensitive keys or secrets in chat arguments and forces new payment providers into Test Mode. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.ProvidersStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Providers.Manage];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["category","alias"],"properties":{"category":{"type":"string","enum":["payment","shipping","tax","fulfilment","exchange-rate","address-lookup"]},"alias":{"type":"string","description":"Provider alias or key (e.g. stripe, paypal, braintree, manual, fedex, avalara)."},"displayName":{"type":"string"},"isTestMode":{"type":"boolean","description":"Payment providers only. Forced true on initial creation for safety."},"isVaultingEnabled":{"type":"boolean"},"enableAfterSave":{"type":"boolean","description":"Default for a new configuration: true."},"configuration":{"type":"object","additionalProperties":{"type":"string"},"description":"Non-sensitive provider configuration fields ONLY. Never pass API keys, webhook secrets, or passwords."}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ProviderHandoff, context, arguments, ct);
}
