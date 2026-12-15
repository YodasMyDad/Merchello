using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Inventory;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.LowStock,
    "Low Stock Detected",
    Description = "Fires when a tracked product variant's available stock drops at or below its low-stock threshold.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-box",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Read)]
public sealed class LowStockTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        LowStockTriggerSettings,
        LowStockTriggerOutput,
        MerchelloAutomateLowStockNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateLowStockNotification notification)
    {
        var output = new LowStockTriggerOutput
        {
            ProductId = notification.ProductId,
            ProductRootId = notification.ProductRootId,
            Sku = notification.Sku,
            ProductName = notification.ProductName,
            WarehouseId = notification.WarehouseId,
            WarehouseName = notification.WarehouseName,
            CurrentStock = notification.CurrentStock,
            Threshold = notification.Threshold
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.ProductId,
            notification.WarehouseId,
            notification.CurrentStock,
            notification.StoreId);
    }

    protected override bool CanHandle(LowStockTriggerOutput output, LowStockTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalGuid(settings.WarehouseId, output.WarehouseId)
            && MatchesOptionalMaxInt(settings.MaxStock, output.CurrentStock);
    }
}
