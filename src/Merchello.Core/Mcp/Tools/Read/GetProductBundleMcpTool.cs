using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetProductBundleMcpTool(IProductBundleService bundleService) : IMcpTool
{
    public string Name => "get_product_bundle";
    public string Description => "Gets product bundle/composite configuration including fulfilment mode, component variants and quantities, dynamic stock calculation, and component COGS.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["productId"],"properties":{"productId":{"type":"string","format":"uuid","description":"Variant Product ID to inspect."},"warehouseId":{"type":"string","format":"uuid","description":"Optional warehouse UUID for dynamic component stock calculation."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["componentName", "componentSku", "productName", "sku"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var productId = McpToolJsonHelper.GetOptionalGuid(arguments, "productId");
        if (!productId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid productId UUID is required.");
        }

        var warehouseId = McpToolJsonHelper.GetOptionalGuid(arguments, "warehouseId");
        var config = await bundleService.GetBundleConfigAsync(productId.Value, warehouseId, ct);
        if (config == null)
        {
            return McpToolResult.Error("not_found", $"Product '{productId}' was not found.");
        }

        var cogs = config.IsBundle ? await bundleService.CalculateBundleCogsAsync(productId.Value, ct) : 0m;
        return McpToolResult.Ok(new
        {
            productId = config.ProductId,
            isBundle = config.IsBundle,
            fulfilmentMode = config.FulfilmentMode.ToString(),
            computedAvailableStock = config.ComputedAvailableStock,
            calculatedComponentCogs = cogs,
            components = config.Components
        });
    }
}
