using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Lists products that are currently at or below their reorder point across one or all warehouses.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetStockAlerts,
    "Get Merchello Stock Alerts",
    ScopeId = MerchelloAIConstants.ToolScopes.CatalogRead,
    Tags = ["merchello", "inventory", "stock", "warehouses"])]
public sealed class GetStockAlertsTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetStockAlertsArgs>
{
    public override string Description =>
        "Gets Merchello low-stock and out-of-stock inventory alerts across all warehouses or a specific warehouse, including available stock, reserved stock, and reorder points.";

    protected override string? DescribeInvocation(GetStockAlertsArgs args)
        => args.WarehouseId.HasValue
            ? $"Checking stock alerts for warehouse {args.WarehouseId.Value}"
            : "Checking Merchello low-stock alerts across all warehouses";

    protected override async Task<object> ExecuteAsync(
        GetStockAlertsArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Catalog.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Catalog.Read);
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var warehouseService = scope.ServiceProvider.GetRequiredService<IWarehouseService>();
        var limit = Math.Clamp(args.Limit, 1, 100);
        var items = await MerchelloAIStoreScopeHelper.GetScopedLowStockProductsAsync(
            scope.ServiceProvider,
            warehouseService,
            args.WarehouseId,
            cancellationToken);

        var sorted = items
            .OrderBy(i => i.AvailableStock)
            .ThenBy(i => i.ProductName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new
        {
            warehouseId = args.WarehouseId,
            totalAlerts = sorted.Count,
            outOfStockCount = sorted.Count(i => i.AvailableStock <= 0),
            items = sorted.Take(limit).Select(i => new
            {
                productId = i.ProductId,
                productName = MerchelloAIOutputSanitizer.WrapText(i.ProductName),
                sku = MerchelloAIOutputSanitizer.WrapText(i.Sku),
                stock = i.Stock,
                reservedStock = i.ReservedStock,
                availableStock = i.AvailableStock,
                reorderPoint = i.ReorderPoint,
                reorderQuantity = i.ReorderQuantity
            }).ToList()
        };
    }
}
