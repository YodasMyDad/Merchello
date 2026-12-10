using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetStockAlertsMcpTool(
    IWarehouseService warehouseService,
    IMerchelloStoreSettingsService storeSettingsService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IMcpTool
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

        HashSet<Guid>? allowedWarehouseIds = null;
        HashSet<Guid>? allowedProductRootIds = null;
        if (storeContext != null &&
            multiStoreService != null &&
            !storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId != Guid.Empty)
        {
            allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
            allowedProductRootIds = await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
        }

        List<WarehouseInventoryItem> lowStockItems;
        if (allowedWarehouseIds != null)
        {
            if (warehouseId.HasValue)
            {
                lowStockItems = allowedWarehouseIds.Contains(warehouseId.Value)
                    ? await warehouseService.GetLowStockProducts(warehouseId.Value, ct)
                    : [];
            }
            else if (allowedWarehouseIds.Count == 0)
            {
                lowStockItems = [];
            }
            else
            {
                lowStockItems = [];
                foreach (var allowedWhId in allowedWarehouseIds)
                {
                    var itemsForWh = await warehouseService.GetLowStockProducts(allowedWhId, ct);
                    lowStockItems.AddRange(itemsForWh);
                }
            }
        }
        else
        {
            lowStockItems = await warehouseService.GetLowStockProducts(warehouseId, ct);
        }

        if (allowedProductRootIds != null && lowStockItems.Count > 0)
        {
            if (allowedProductRootIds.Count == 0)
            {
                lowStockItems = [];
            }
            else if (efCoreScopeProvider != null)
            {
                var productIds = lowStockItems.Select(i => i.ProductId).Distinct().ToList();
                var allowedProductIds = new HashSet<Guid>();
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await scope.ExecuteWithContextAsync<bool>(async db =>
                    {
                        foreach (var chunk in productIds.Chunk(500))
                        {
                            var chunkIds = chunk.ToList();
                            var matched = await db.Products
                                .AsNoTracking()
                                .Where(p => chunkIds.Contains(p.Id) && allowedProductRootIds.Contains(p.ProductRootId))
                                .Select(p => p.Id)
                                .ToListAsync(ct);
                            foreach (var id in matched)
                            {
                                allowedProductIds.Add(id);
                            }
                        }

                        return true;
                    });
                    scope.Complete();
                }

                lowStockItems = lowStockItems.Where(i => allowedProductIds.Contains(i.ProductId)).ToList();
            }
        }

        return McpToolResult.Ok(new
        {
            storeLowStockThreshold = runtime.Merchello.LowStockThreshold,
            totalAlerts = lowStockItems.Count,
            items = lowStockItems.Take(limit).ToList()
        });
    }
}
