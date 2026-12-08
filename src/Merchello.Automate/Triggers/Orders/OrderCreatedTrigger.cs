using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.OrderCreated,
    "Order Created",
    Description = "Fires when a new Merchello fulfilment order is created.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-shopping-basket-alt-2",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class OrderCreatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        OrderCreatedTriggerSettings,
        OrderCreatedTriggerOutput,
        MerchelloAutomateOrderCreatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateOrderCreatedNotification notification)
    {
        var output = new OrderCreatedTriggerOutput
        {
            OrderId = notification.OrderId,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            WarehouseId = notification.WarehouseId,
            WarehouseName = notification.WarehouseName,
            Status = notification.Status,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            MemberKey = notification.MemberKey,
            SourceType = notification.SourceType,
            Total = notification.Total,
            CurrencyCode = notification.CurrencyCode,
            TotalInStoreCurrency = notification.TotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            ShippingCost = notification.ShippingCost,
            ItemCount = notification.ItemCount,
            DateCreatedUtc = notification.DateCreatedUtc,
            StoreId = notification.StoreId,
            StoreKey = notification.StoreKey
        };

        yield return CreateTriggerEvent(notification, output, notification.OrderId);
    }

    protected override bool CanHandle(OrderCreatedTriggerOutput output, OrderCreatedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalStore(settings.StoreId, output.StoreId)
            && MatchesOptionalGuid(settings.WarehouseId, output.WarehouseId)
            && MatchesOptionalString(settings.SourceType, output.SourceType)
            && MatchesOptionalMinDecimal(settings.MinTotalInStoreCurrency, output.TotalInStoreCurrency);
    }
}
