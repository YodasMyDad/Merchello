using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Platform;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.DigitalProductDelivered,
    "Digital Product Delivered",
    Description = "Fires when digital download links are provisioned for a paid invoice (emits safe file metadata without secret download tokens).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-download-alt",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class DigitalProductDeliveredTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        DigitalProductDeliveredTriggerSettings,
        DigitalProductDeliveredTriggerOutput,
        MerchelloAutomateDigitalProductDeliveredNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateDigitalProductDeliveredNotification notification)
    {
        var output = new DigitalProductDeliveredTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            LinkCount = notification.LinkCount,
            FileNames = notification.FileNames,
            EarliestExpiryUtc = notification.EarliestExpiryUtc,
            DeliveredAtUtc = notification.DeliveredAtUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.InvoiceId, notification.LinkCount, notification.DeliveredAtUtc);
    }

    protected override bool CanHandle(
        DigitalProductDeliveredTriggerOutput output,
        DigitalProductDeliveredTriggerSettings? settings) =>
        settings is null || MatchesOptionalMinInt(settings.MinLinkCount, output.LinkCount);
}
