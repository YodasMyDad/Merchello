using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListWarehousesMcpTool(
    IWarehouseService warehouseService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpTool
{
    public string Name => "list_warehouses";
    public string Description => "Lists warehouses with addresses, service regions, supplier link, and shipping option counts.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "supplierName", "addressSummary"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var warehouses = await warehouseService.GetWarehouseListAsync(ct);
        if (storeContext != null &&
            multiStoreService != null &&
            !storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId != Guid.Empty)
        {
            var allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
            if (allowedWarehouseIds != null)
            {
                warehouses = warehouses.Where(w => allowedWarehouseIds.Contains(w.Id)).ToList();
            }
        }

        var details = new List<object>(warehouses.Count);
        foreach (var w in warehouses)
        {
            var detail = await warehouseService.GetWarehouseDetailAsync(w.Id, ct);
            details.Add(detail ?? (object)w);
        }

        return McpToolResult.Ok(new { warehouses = details });
    }
}
