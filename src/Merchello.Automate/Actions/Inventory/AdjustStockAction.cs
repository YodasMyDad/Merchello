using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Inventory;

[Action(
    MerchelloAutomateConstants.ActionAliases.AdjustStock,
    "Adjust / Set Warehouse Stock",
    Description = "Adjusts stock by a delta or sets absolute stock for a product variant at a warehouse via Merchello's inventory ledger.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-box",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Write)]
public sealed class AdjustStockAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<AdjustStockActionSettings, AdjustStockActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<AdjustStockActionSettings>();
        if (!TryParseRequiredGuid(settings.ProductId, nameof(settings.ProductId), out var productId, out var prodErr))
        {
            return prodErr!;
        }

        if (!TryParseRequiredGuid(settings.WarehouseId, nameof(settings.WarehouseId), out var warehouseId, out var whErr))
        {
            return whErr!;
        }

        var isSetAbsolute = string.Equals(settings.Mode, "SetAbsolute", StringComparison.OrdinalIgnoreCase);
        if (isSetAbsolute && settings.Quantity < 0)
        {
            return FailValidation("Absolute stock quantity cannot be negative.");
        }

        if (!isSetAbsolute && settings.Quantity == 0)
        {
            return FailValidation("Stock delta adjustment cannot be zero.");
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
            var inventoryService = scope.ServiceProvider.GetService<IInventoryService>();

            var actorName = FormatActorName(context);
            var reason = string.IsNullOrWhiteSpace(settings.Reason)
                ? $"Stock updated by {actorName}"
                : settings.Reason.Trim();

            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = isSetAbsolute
                ? await warehouseService.SetProductStock(
                    new SetProductStockParameters
                    {
                        ProductId = productId,
                        WarehouseId = warehouseId,
                        Stock = settings.Quantity,
                        Reason = reason,
                        ActorName = actorName
                    },
                    cancellationToken)
                : await warehouseService.AdjustStock(
                    new StockAdjustmentParameters
                    {
                        ProductId = productId,
                        WarehouseId = warehouseId,
                        Adjustment = settings.Quantity,
                        Reason = reason,
                        ActorName = actorName
                    },
                    cancellationToken);

            if (!result.Success)
            {
                return FailFromCrudResult(context, result, $"Failed to update stock for product {productId} at warehouse {warehouseId}.");
            }

            var available = inventoryService is not null
                ? await inventoryService.GetAvailableStockAsync(productId, warehouseId, cancellationToken)
                : 0;

            context.LogInfo($"Updated stock for product {productId} at warehouse {warehouseId} ({settings.Mode}: {settings.Quantity}, available: {available}).");
            return Success(new AdjustStockActionOutput
            {
                ProductId = productId,
                WarehouseId = warehouseId,
                Mode = isSetAbsolute ? "SetAbsolute" : "AdjustDelta",
                Quantity = settings.Quantity,
                AvailableStock = available
            });
        }, cancellationToken, context);
    }
}
