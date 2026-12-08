using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.OrderCustomStatusChanged,
    "Order Custom Status Changed",
    Description = "Fires when a merchant-defined custom sub-status is assigned to, changed on, or cleared from a Merchello order.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-tag",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class OrderCustomStatusChangedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        OrderCustomStatusChangedTriggerSettings,
        OrderCustomStatusChangedTriggerOutput,
        MerchelloAutomateOrderCustomStatusChangedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateOrderCustomStatusChangedNotification notification)
    {
        var output = new OrderCustomStatusChangedTriggerOutput
        {
            OrderId = notification.OrderId,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            WarehouseId = notification.WarehouseId,
            WarehouseName = notification.WarehouseName,
            CoreOrderStatus = notification.CoreOrderStatus,
            PreviousCustomStatusId = notification.PreviousCustomStatusId,
            PreviousCustomStatusAlias = notification.PreviousCustomStatusAlias,
            PreviousCustomStatusName = notification.PreviousCustomStatusName,
            NewCustomStatusId = notification.NewCustomStatusId,
            NewCustomStatusAlias = notification.NewCustomStatusAlias,
            NewCustomStatusName = notification.NewCustomStatusName,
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
            notification.PreviousCustomStatusAlias ?? string.Empty,
            notification.NewCustomStatusAlias ?? string.Empty,
            notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(
        OrderCustomStatusChangedTriggerOutput output,
        OrderCustomStatusChangedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.FromCustomStatusAlias, output.PreviousCustomStatusAlias)
            && MatchesOptionalString(settings.ToCustomStatusAlias, output.NewCustomStatusAlias)
            && MatchesOptionalGuid(settings.WarehouseId, output.WarehouseId);
    }
}
