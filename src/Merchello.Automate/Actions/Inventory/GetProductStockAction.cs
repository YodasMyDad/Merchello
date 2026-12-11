using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.StepTypes;

namespace Merchello.Automate.Actions.Inventory;

[Action(
    MerchelloAutomateConstants.ActionAliases.GetProductStock,
    "Get Product Stock",
    Description = "Retrieves warehouse stock levels for a product variant and branches on In Stock, Low Stock, or Out of Stock.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-box",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Read)]
public sealed class GetProductStockAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<GetProductStockActionSettings, GetProductStockActionOutput>(infrastructure, serviceScopeFactory)
{
    public override IReadOnlyList<StepOutcome> GetOutcomes() =>
    [
        new(MerchelloAutomateConstants.Outcomes.InStock, "In Stock") { IsDefault = true },
        new(MerchelloAutomateConstants.Outcomes.LowStock, "Low Stock"),
        new(MerchelloAutomateConstants.Outcomes.OutOfStock, "Out of Stock")
    ];

    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<GetProductStockActionSettings>();
        if (!TryParseRequiredGuid(settings.ProductId, nameof(settings.ProductId), out var productId, out var prodErr))
        {
            return prodErr!;
        }

        if (!TryParseOptionalGuid(settings.WarehouseId, nameof(settings.WarehouseId), out var warehouseId, out var whErr))
        {
            return whErr!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            if (await ValidateStoreWarehouseAndProductAccessAsync(
                scope.ServiceProvider,
                warehouseId,
                productRootId: null,
                productId,
                cancellationToken) is { } accessDenied)
            {
                return accessDenied;
            }

            var warehouseService = scope.ServiceProvider.GetRequiredService<IWarehouseService>();
            var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();

            var defaultThreshold = 5;
            if (storeSettingsService is not null)
            {
                var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
                defaultThreshold = runtimeSettings.Merchello.LowStockThreshold;
            }

            var levels = await warehouseService.GetProductStockLevels(productId, cancellationToken);
            levels = await FilterWarehouseStockLevelsAsync(scope.ServiceProvider, levels, cancellationToken);
            if (warehouseId.HasValue)
            {
                levels = levels.Where(l => l.WarehouseId == warehouseId.Value).ToList();
            }

            var items = levels.Select(l =>
            {
                var effectiveThreshold = l.ReorderPoint ?? defaultThreshold;
                var available = l.TrackStock ? Math.Max(0, l.Stock - l.ReservedStock) : int.MaxValue;
                return new AutomateWarehouseStockItem
                {
                    WarehouseId = l.WarehouseId,
                    WarehouseName = l.WarehouseName,
                    Stock = l.Stock,
                    ReservedStock = l.ReservedStock,
                    AvailableStock = available,
                    TrackStock = l.TrackStock,
                    ReorderPoint = effectiveThreshold,
                    IsLowStock = l.TrackStock && available <= effectiveThreshold
                };
            }).ToList();

            var trackedItems = items.Where(i => i.TrackStock).ToList();
            var anyUntracked = items.Any(i => !i.TrackStock);
            var totalStock = trackedItems.Sum(i => i.Stock);
            var totalReserved = trackedItems.Sum(i => i.ReservedStock);
            var totalAvailable = trackedItems.Sum(i => i.AvailableStock);
            var effectiveThresholdSum = trackedItems.Count > 0
                ? trackedItems.Max(i => i.ReorderPoint ?? defaultThreshold)
                : defaultThreshold;

            string outcome;
            if (items.Count == 0)
            {
                outcome = MerchelloAutomateConstants.Outcomes.OutOfStock;
            }
            else if (anyUntracked)
            {
                outcome = MerchelloAutomateConstants.Outcomes.InStock;
            }
            else if (totalAvailable <= 0)
            {
                outcome = MerchelloAutomateConstants.Outcomes.OutOfStock;
            }
            else if (trackedItems.All(i => i.IsLowStock) || totalAvailable <= effectiveThresholdSum)
            {
                outcome = MerchelloAutomateConstants.Outcomes.LowStock;
            }
            else
            {
                outcome = MerchelloAutomateConstants.Outcomes.InStock;
            }

            var output = new GetProductStockActionOutput
            {
                ProductId = productId,
                WarehouseId = warehouseId,
                TrackStock = !anyUntracked && trackedItems.Count > 0,
                TotalStock = totalStock,
                TotalReserved = totalReserved,
                TotalAvailable = anyUntracked ? int.MaxValue : totalAvailable,
                EffectiveLowStockThreshold = effectiveThresholdSum,
                StockState = outcome,
                Warehouses = items
            };

            context.LogInfo($"Checked stock for product {productId}: state={outcome}, available={totalAvailable}.");
            return SuccessWithOutcome(outcome, output);
        }, cancellationToken, context);
    }
}
