using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListShippingOptionsMcpTool(
    IShippingOptionService shippingOptionService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IMcpTool
{
    public string Name => "list_shipping_options";
    public string Description => "Lists shipping options with regional costs, weight tiers, postcode rules, and delivery estimates.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"warehouseId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "warehouseName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var warehouseId = McpToolJsonHelper.GetOptionalGuid(arguments, "warehouseId");
        var list = await shippingOptionService.GetAllAsync(ct);
        if (storeContext != null &&
            multiStoreService != null &&
            !storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId != Guid.Empty)
        {
            var allowedWarehouseIds = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
            if (allowedWarehouseIds != null)
            {
                list = list.Where(o => allowedWarehouseIds.Contains(o.WarehouseId)).ToList();
            }
        }

        if (warehouseId.HasValue)
        {
            list = list.Where(o => o.WarehouseId == warehouseId.Value).ToList();
        }

        var detailed = new List<object>(list.Count);
        foreach (var opt in list)
        {
            var detail = await shippingOptionService.GetByIdAsync(opt.Id, ct);
            detailed.Add(detail ?? (object)opt);
        }

        return McpToolResult.Ok(new { shippingOptions = detailed });
    }
}
