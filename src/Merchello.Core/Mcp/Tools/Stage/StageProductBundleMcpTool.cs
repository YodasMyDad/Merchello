using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageProductBundleMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_product_bundle";
    public string Description => "Stages configuring a product variant as a composite bundle (fulfilment mode and component variant quantities) for human approval in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";
    public string RequiredScope => McpScopes.CatalogStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","required":["productId"],"properties":{"productId":{"type":"string","format":"uuid"},"isBundle":{"type":"boolean","description":"Must be true to turn a normal product into a bundle."},"fulfilmentMode":{"type":"string","enum":["PrePacked","ExplodeComponents"],"description":"Default when creating: PrePacked."},"components":{"type":"array","items":{"type":"object","required":["componentProductId","quantity"],"properties":{"componentProductId":{"type":"string","format":"uuid"},"quantity":{"type":"integer","minimum":1,"default":1},"isOptional":{"type":"boolean","default":false},"priceAdjustment":{"type":["number","null"]},"sortOrder":{"type":"integer","default":0}}},"description":"The complete list of components. It replaces the current one."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ProductBundle, context, arguments, ct);
}
