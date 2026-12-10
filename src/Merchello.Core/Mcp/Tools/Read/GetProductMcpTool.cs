using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetProductMcpTool(
    IProductService productService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpTool
{
    public string Name => "get_product";
    public string Description => "Gets full details of a product root including options, variants, prices, stock, warehouses, tax group, collections, and digital product settings.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["productRootId"],"properties":{"productRootId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["rootName", "name", "description", "metaDescription", "pageTitle", "sku", "gtin", "supplierSku"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var productRootId = McpToolJsonHelper.GetOptionalGuid(arguments, "productRootId");
        if (!productRootId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid productRootId UUID is required.");
        }

        if (storeContext != null &&
            multiStoreService != null &&
            !storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId != Guid.Empty)
        {
            var allowedProductRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
            if (allowedProductRootIds != null && !allowedProductRootIds.Contains(productRootId.Value))
            {
                return McpToolResult.Error("not_found", $"Product root '{productRootId}' was not found.");
            }
        }

        var detail = await productService.GetProductRootWithDetails(productRootId.Value, ct);
        if (detail == null)
        {
            return McpToolResult.Error("not_found", $"Product root '{productRootId}' was not found.");
        }

        return McpToolResult.Ok(detail);
    }
}
