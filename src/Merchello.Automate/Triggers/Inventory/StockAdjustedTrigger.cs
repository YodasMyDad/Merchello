using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Inventory;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.StockAdjusted,
    "Stock Adjusted",
    Description = "Fires when a product variant's warehouse stock is manually adjusted.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-box",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Read)]
public sealed class StockAdjustedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        StockAdjustedTriggerSettings,
        StockAdjustedTriggerOutput,
        MerchelloAutomateStockAdjustedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateStockAdjustedNotification notification)
    {
        var output = new StockAdjustedTriggerOutput
        {
            ProductId = notification.ProductId,
            ProductRootId = notification.ProductRootId,
            Sku = notification.Sku,
            ProductName = notification.ProductName,
            WarehouseId = notification.WarehouseId,
            WarehouseName = notification.WarehouseName,
            PreviousStock = notification.PreviousStock,
            NewStock = notification.NewStock,
            Change = notification.Change,
            Direction = notification.Direction,
            Reason = notification.Reason,
            AdjustedAtUtc = notification.AdjustedAtUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.ProductId,
            notification.WarehouseId,
            notification.PreviousStock,
            notification.NewStock,
            notification.AdjustedAtUtc,
            notification.StoreId);
    }

    protected override bool CanHandle(StockAdjustedTriggerOutput output, StockAdjustedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        if (!MatchesOptionalGuid(settings.WarehouseId, output.WarehouseId))
        {
            return false;
        }

        if (!MatchesOptionalMinInt(settings.MinAbsoluteChange, Math.Abs(output.Change)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(settings.Direction))
        {
            var filter = settings.Direction.Trim();
            if (string.Equals(filter, "OutOfStock", StringComparison.OrdinalIgnoreCase))
            {
                return output.NewStock <= 0;
            }

            if (string.Equals(filter, "Increased", StringComparison.OrdinalIgnoreCase))
            {
                return output.Change > 0;
            }

            if (string.Equals(filter, "Decreased", StringComparison.OrdinalIgnoreCase))
            {
                return output.Change < 0;
            }

            return string.Equals(filter, output.Direction, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }
}
