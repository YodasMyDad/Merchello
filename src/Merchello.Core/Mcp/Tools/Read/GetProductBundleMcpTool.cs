using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetProductBundleMcpTool(
    IProductBundleService bundleService,
    IProductService? productService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpTool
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
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var productId = McpToolJsonHelper.GetOptionalGuid(arguments, "productId");
        if (!productId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid productId UUID is required.");
        }

        var warehouseId = McpToolJsonHelper.GetOptionalGuid(arguments, "warehouseId");

        if (warehouseId.HasValue)
        {
            var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
            if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(warehouseId.Value))
            {
                return McpToolResult.Error("not_found", $"Warehouse '{warehouseId}' was not found.");
            }
        }

        var allowedRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedRootIds != null)
        {
            if (productService == null)
            {
                return McpToolResult.Error("not_found", $"Product '{productId}' was not found.");
            }

            var targetVariants = await productService.GetVariantsByIds([productId.Value], ct);
            var targetVariant = targetVariants.FirstOrDefault(v => v.Id == productId.Value);
            if (targetVariant == null || !allowedRootIds.Contains(targetVariant.ProductRootId))
            {
                return McpToolResult.Error("not_found", $"Product '{productId}' was not found.");
            }
        }

        var config = await bundleService.GetBundleConfigAsync(productId.Value, warehouseId, ct);
        if (config == null)
        {
            return McpToolResult.Error("not_found", $"Product '{productId}' was not found.");
        }

        if (allowedRootIds != null && config.Components.Count > 0)
        {
            var componentIds = config.Components
                .Select(c => c.ComponentProductId)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();
            if (componentIds.Count > 0)
            {
                if (productService == null)
                {
                    return McpToolResult.Error("not_found", $"Product '{productId}' was not found.");
                }

                var componentVariants = await productService.GetVariantsByIds(componentIds, ct);
                var byId = componentVariants.ToDictionary(v => v.Id);
                if (componentIds.Any(id => !byId.TryGetValue(id, out var comp) || !allowedRootIds.Contains(comp.ProductRootId)))
                {
                    return McpToolResult.Error("not_found", $"Product '{productId}' was not found.");
                }
            }
        }

        var cogs = config.IsBundle ? await bundleService.CalculateBundleCogsAsync(productId.Value, ct) : 0m;
        return McpToolResult.Ok(new
        {
            productId = config.ProductId,
            isBundle = config.IsBundle,
            fulfilmentMode = config.FulfilmentMode.ToString(),
            computedAvailableStock = config.ComputedAvailableStock,
            calculatedComponentCogs = cogs,
            components = config.Components,
            hiddenComponentCount = config.HiddenComponentCount
        });
    }
}
