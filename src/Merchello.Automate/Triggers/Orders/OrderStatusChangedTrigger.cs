using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.OrderStatusChanged,
    "Order Status Changed",
    Description = "Fires when a Merchello order transitions from one lifecycle status to another.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-sync",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class OrderStatusChangedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        OrderStatusChangedTriggerSettings,
        OrderStatusChangedTriggerOutput,
        MerchelloAutomateOrderStatusChangedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateOrderStatusChangedNotification notification)
    {
        var output = new OrderStatusChangedTriggerOutput
        {
            OrderId = notification.OrderId,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            WarehouseId = notification.WarehouseId,
            WarehouseName = notification.WarehouseName,
            OldStatus = notification.OldStatus,
            NewStatus = notification.NewStatus,
            Reason = notification.Reason,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            TotalInStoreCurrency = notification.TotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.OrderId,
            notification.OldStatus,
            notification.NewStatus,
            notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(OrderStatusChangedTriggerOutput output, OrderStatusChangedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.FromStatus, output.OldStatus)
            && MatchesOptionalString(settings.ToStatus, output.NewStatus)
            && MatchesOptionalGuid(settings.WarehouseId, output.WarehouseId);
    }
}
