using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageUpdateProductMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_update_product";

    public string Description =>
        "Stages edits to an existing product root and/or its variants (name, descriptions, SEO, prices, stock, tax group, collections, availability) with exact before/after diff for human review in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["productRootId"],"properties":{"productRootId":{"type":"string"},"rootUpdates":{"type":"object","properties":{"rootName":{"type":"string"},"description":{"type":["string","null"]},"pageTitle":{"type":["string","null"]},"metaDescription":{"type":["string","null"]},"taxGroupId":{"type":"string"},"productTypeId":{"type":"string"},"collectionIds":{"type":"array","items":{"type":"string"}},"warehouseIds":{"type":"array","items":{"type":"string"}},"shoppingFeedBrand":{"type":["string","null"]},"googleShoppingFeedCategory":{"type":["string","null"]}}},"variantUpdates":{"type":"array","items":{"type":"object","required":["variantId"],"properties":{"variantId":{"type":"string"},"name":{"type":"string"},"sku":{"type":["string","null"]},"gtin":{"type":["string","null"]},"price":{"type":"number","minimum":0},"costOfGoods":{"type":"number","minimum":0},"onSale":{"type":"boolean"},"previousPrice":{"type":["number","null"]},"availableForPurchase":{"type":"boolean"},"canPurchase":{"type":"boolean"},"hsCode":{"type":["string","null"]},"stockUpdates":{"type":"array","items":{"type":"object","required":["warehouseId"],"properties":{"warehouseId":{"type":"string"},"stock":{"type":"integer","minimum":0,"description":"New stock level. Leave it out to change only the other values."},"reorderPoint":{"type":["integer","null"]},"trackStock":{"type":"boolean","description":"Default when creating: true."}}}}}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.UpdateProduct, context, arguments, ct);
}
