using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Fulfilment;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ShipmentStatusChanged,
    "Shipment Status Changed",
    Description = "Fires when a Merchello shipment transitions between Preparing, Shipped, Delivered, or Cancelled.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-truck",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class ShipmentStatusChangedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ShipmentStatusChangedTriggerSettings,
        ShipmentStatusChangedTriggerOutput,
        MerchelloAutomateShipmentStatusChangedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateShipmentStatusChangedNotification notification)
    {
        var output = new ShipmentStatusChangedTriggerOutput
        {
            ShipmentId = notification.ShipmentId,
            OrderId = notification.OrderId,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            WarehouseId = notification.WarehouseId,
            OldStatus = notification.OldStatus,
            NewStatus = notification.NewStatus,
            Carrier = notification.Carrier,
            TrackingNumber = notification.TrackingNumber,
            TrackingUrl = notification.TrackingUrl,
            CustomerEmail = notification.CustomerEmail
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.ShipmentId,
            notification.OldStatus,
            notification.NewStatus,
            notification.EventId);
    }

    protected override bool CanHandle(ShipmentStatusChangedTriggerOutput output, ShipmentStatusChangedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.FromStatus, output.OldStatus)
            && MatchesOptionalString(settings.ToStatus, output.NewStatus)
            && MatchesOptionalString(settings.Carrier, output.Carrier);
    }
}
