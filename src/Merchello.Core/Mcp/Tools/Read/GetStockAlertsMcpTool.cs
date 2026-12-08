using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetStockAlertsMcpTool(
    IWarehouseService warehouseService,
    IMerchelloStoreSettingsService storeSettingsService) : IMcpTool
{
    public string Name => "get_stock_alerts";
    public string Description => "Returns tracked product variants that are low-stock or out-of-stock using each warehouse's ReorderPoint with the store's LowStockThreshold fallback.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"warehouseId":{"type":"string","format":"uuid"},"limit":{"type":"integer","minimum":1,"maximum":100,"default":50}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["productName", "sku", "warehouseName"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var warehouseId = McpToolJsonHelper.GetOptionalGuid(arguments, "warehouseId");
        var limit = McpToolJsonHelper.GetInt(arguments, "limit", 50, 1, 100);
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);

        var lowStockItems = await warehouseService.GetLowStockProducts(warehouseId, ct);
        return McpToolResult.Ok(new
        {
            storeLowStockThreshold = runtime.Merchello.LowStockThreshold,
            totalAlerts = lowStockItems.Count,
            items = lowStockItems.Take(limit).ToList()
        });
    }
}
