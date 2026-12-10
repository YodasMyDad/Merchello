using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageCreateDraftOrderMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_create_draft_order";
    public string Description => "Stages creating a B2B quote / Draft Order for human review and typed confirmation ('CREATE DRAFT ORDER') in Backoffice. Never auto-charges or sends payment links.";
    public string RequiredScope => McpScopes.OrdersStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","required":["lineItems"],"properties":{"customerId":{"type":"string","format":"uuid"},"customerEmail":{"type":"string"},"currencyCode":{"type":"string"},"taxExempt":{"type":"boolean","default":false},"selectedShippingOptionId":{"type":"string","format":"uuid"},"shippingName":{"type":"string"},"shippingAmount":{"type":"number","minimum":0,"default":0},"discountAmount":{"type":"number","minimum":0,"default":0},"discountDescription":{"type":"string"},"reserveInventory":{"type":"boolean","default":false},"reserveInventoryMinutes":{"type":"integer","minimum":1},"purchaseOrder":{"type":"string"},"notes":{"type":"string"},"lineItems":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object","required":["name","quantity","unitPrice"],"properties":{"productId":{"type":"string","format":"uuid"},"warehouseId":{"type":"string","format":"uuid"},"sku":{"type":"string"},"name":{"type":"string"},"quantity":{"type":"integer","minimum":1},"unitPrice":{"type":"number","minimum":0},"isTaxable":{"type":"boolean","default":true},"taxGroupId":{"type":"string","format":"uuid"}}}}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["title", "summary", "oldValue", "newValue"], StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.CreateDraftOrder, context, arguments, ct);
}
