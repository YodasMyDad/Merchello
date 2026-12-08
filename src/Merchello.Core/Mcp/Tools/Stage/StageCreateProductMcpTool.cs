using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageCreateProductMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_create_product";

    public string Description =>
        "Stages creation of a single ProductRoot with default variant, optional options/variants, warehouse assignment, and digital settings for human review in Backoffice. For 2+ products or spreadsheets, prefer stage_product_import.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["rootName","price"],"properties":{"rootName":{"type":"string"},"variantName":{"type":"string"},"sku":{"type":"string"},"gtin":{"type":"string"},"price":{"type":"number","minimum":0},"costOfGoods":{"type":"number","minimum":0,"default":0},"availableForPurchase":{"type":"boolean","default":true},"canPurchase":{"type":"boolean","default":true},"trackStock":{"type":"boolean"},"initialStock":{"type":"integer","minimum":0},"taxGroupId":{"type":"string"},"taxGroupName":{"type":"string"},"productTypeId":{"type":"string"},"productTypeName":{"type":"string"},"collectionIds":{"type":"array","items":{"type":"string"}},"warehouseIds":{"type":"array","items":{"type":"string"}},"isDigitalProduct":{"type":"boolean","default":false},"digitalDeliveryMethod":{"type":"string","enum":["InstantDownload","EmailDelivered"]},"downloadLinkExpiryDays":{"type":"integer"},"maxDownloadsPerLink":{"type":"integer"},"description":{"type":"string"},"pageTitle":{"type":"string"},"metaDescription":{"type":"string"},"shoppingFeedBrand":{"type":"string"},"googleShoppingFeedCategory":{"type":"string"},"options":{"type":"array","items":{"type":"object"}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.CreateProduct, context, arguments, ct);
}
