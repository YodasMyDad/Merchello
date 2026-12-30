using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageCreateManualOrderMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_create_manual_order";

    public string Description =>
        "Stages a manual draft order with calculated tax preview for human review and CREATE ORDER typed confirmation in Backoffice. " +
        "Prices are in the store currency and on the store's own terms: with tax when the store's prices include tax, otherwise without. " +
        "The answer says which in pricesIncludeTax.";

    public string RequiredScope => McpScopes.OrdersStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["billingAddress","customItems"],"properties":{"billingAddress":{"type":"object","required":["countryCode","email"],"properties":{"name":{"type":"string"},"company":{"type":"string"},"addressOne":{"type":"string"},"addressTwo":{"type":"string"},"townCity":{"type":"string"},"countyState":{"type":"string"},"regionCode":{"type":"string"},"postalCode":{"type":"string"},"country":{"type":"string"},"countryCode":{"type":"string"},"email":{"type":"string"},"phone":{"type":"string"}}},"shippingAddress":{"type":"object"},"customItems":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object","required":["name","price","quantity"],"properties":{"name":{"type":"string"},"sku":{"type":"string"},"price":{"type":"number","minimum":0,"description":"For one unit, on the store's own terms: with tax when the store's prices include tax, otherwise without."},"cost":{"type":"number","minimum":0},"quantity":{"type":"integer","minimum":1},"taxGroupId":{"type":"string"},"isPhysicalProduct":{"type":"boolean","default":true}}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.CreateManualOrder, context, arguments, ct);
}
