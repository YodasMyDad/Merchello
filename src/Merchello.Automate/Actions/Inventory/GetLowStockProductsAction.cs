using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Inventory;

[Action(
    MerchelloAutomateConstants.ActionAliases.GetLowStockProducts,
    "Get Low Stock Products",
    Description = "Retrieves tracked product variants currently at or below their low-stock threshold for scheduled reorder digests.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-box",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Read)]
public sealed class GetLowStockProductsAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory,
    IOptionsMonitor<MerchelloAutomateOptions> optionsMonitor)
    : MerchelloActionBase<GetLowStockProductsActionSettings, GetLowStockProductsActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<GetLowStockProductsActionSettings>();
        if (!TryParseOptionalGuid(settings.WarehouseId, nameof(settings.WarehouseId), out var warehouseId, out var whErr))
        {
            return whErr!;
        }

        var hardCap = Math.Clamp(optionsMonitor.CurrentValue.MaxSearchResults, 1, 100);
        var limit = Math.Clamp(settings.MaxResults ?? hardCap, 1, hardCap);

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            if (warehouseId.HasValue &&
                await ValidateStoreWarehouseAndProductAccessAsync(
                    scope.ServiceProvider,
                    warehouseId,
                    productRootId: null,
                    productId: null,
                    cancellationToken) is { } accessDenied)
            {
                return accessDenied;
            }

            var warehouseService = scope.ServiceProvider.GetRequiredService<IWarehouseService>();

            var lowStock = await GetScopedLowStockProductsAsync(
                scope.ServiceProvider,
                warehouseService,
                warehouseId,
                cancellationToken);
            var items = lowStock.Take(limit).Select(item => new AutomateLowStockProductItem
            {
                ProductId = item.ProductId,
                ProductName = item.ProductName,
                Sku = item.Sku,
                Stock = item.Stock,
                ReservedStock = item.ReservedStock,
                AvailableStock = item.AvailableStock,
                ReorderPoint = item.ReorderPoint,
                ReorderQuantity = item.ReorderQuantity
            }).ToList();

            context.LogInfo($"Retrieved {lowStock.Count} low-stock product(s); returning {items.Count}.");
            return Success(new GetLowStockProductsActionOutput
            {
                WarehouseId = warehouseId,
                TotalCount = lowStock.Count,
                ReturnedCount = items.Count,
                HasMore = lowStock.Count > items.Count,
                Products = items
            });
        }, cancellationToken, context);
    }
}
