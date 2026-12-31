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

        if (!TryParseOptionalInt(settings.Quantity, nameof(settings.Quantity), out var parsedQuantity, out var quantityErr))
        {
            return quantityErr!;
        }

        if (parsedQuantity is not { } quantity)
        {
            return FailValidation("Quantity is required.");
        }

        if (!TryParseChoice(settings.Mode, nameof(settings.Mode), "AdjustDelta", "SetAbsolute", out var isSetAbsolute, out var isSetAbsoluteErr))
        {
            return isSetAbsoluteErr!;
        }

        if (isSetAbsolute && quantity < 0)
        {
            return FailValidation("Absolute stock quantity cannot be negative.");
        }

        if (!isSetAbsolute && quantity == 0)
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
            var movementId = ResolveRecordId(context, "automate-stock");
            var result = isSetAbsolute
                ? await warehouseService.SetProductStock(
                    new SetProductStockParameters
                    {
                        ProductId = productId,
                        WarehouseId = warehouseId,
                        MovementId = movementId,
                        Stock = quantity,
                        Reason = reason,
                        ActorName = actorName
                    },
                    cancellationToken)
                : await warehouseService.AdjustStock(
                    new StockAdjustmentParameters
                    {
                        ProductId = productId,
                        WarehouseId = warehouseId,
                        MovementId = movementId,
                        Adjustment = quantity,
                        Reason = reason,
                        ActorName = actorName
                    },
                    cancellationToken);

            if (!result.Success)
            {
                return FailFromCrudResult(context, result, $"Failed to update stock for product {productId} at warehouse {warehouseId}.");
            }

            LogWarnings(context, result);

            // The stock is already changed. A timeout from here on would fail the step, and the retry would change it again.
            var available = inventoryService is not null
                ? await inventoryService.GetAvailableStockAsync(productId, warehouseId, CancellationToken.None)
                : 0;

            context.LogInfo($"Updated stock for product {productId} at warehouse {warehouseId} ({settings.Mode}: {quantity}, available: {available}).");
            return Success(new AdjustStockActionOutput
            {
                ProductId = productId,
                WarehouseId = warehouseId,
                Mode = isSetAbsolute ? "SetAbsolute" : "AdjustDelta",
                Quantity = quantity,
                AvailableStock = available
            });
        }, cancellationToken, context);
    }
}
