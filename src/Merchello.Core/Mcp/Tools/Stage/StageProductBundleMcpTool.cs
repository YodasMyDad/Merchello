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
    public string Description => "Stages configuring a product variant as a composite bundle (fulfilment mode and component variant quantities) for human approval in Backoffice.";
    public string RequiredScope => McpScopes.CatalogStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","required":["productId","isBundle"],"properties":{"productId":{"type":"string","format":"uuid"},"isBundle":{"type":"boolean"},"fulfilmentMode":{"type":"string","enum":["PrePacked","ExplodeComponents"],"default":"PrePacked"},"components":{"type":"array","items":{"type":"object","required":["componentProductId","quantity"],"properties":{"componentProductId":{"type":"string","format":"uuid"},"quantity":{"type":"integer","minimum":1,"default":1},"isOptional":{"type":"boolean","default":false},"priceAdjustment":{"type":"number"},"sortOrder":{"type":"integer","default":0}}}}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["title", "summary", "oldValue", "newValue"], StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ProductBundle, context, arguments, ct);
}
