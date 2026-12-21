using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Returns;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ReturnApproved,
    "Return Approved",
    Description = "Fires when a Merchello return request (RMA) is approved.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-check",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class ReturnApprovedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ReturnApprovedTriggerSettings,
        ReturnApprovedTriggerOutput,
        MerchelloAutomateReturnApprovedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateReturnApprovedNotification notification)
    {
        var output = new ReturnApprovedTriggerOutput
        {
            ReturnId = notification.ReturnId,
            RmaNumber = notification.RmaNumber,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            ReturnType = notification.ReturnType,
            ApprovedBy = notification.ApprovedBy,
            Carrier = notification.Carrier,
            TrackingNumber = notification.TrackingNumber,
            DateApprovedUtc = notification.DateApprovedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.ReturnId, notification.DateApprovedUtc);
    }

    protected override bool CanHandle(ReturnApprovedTriggerOutput output, ReturnApprovedTriggerSettings? settings)
        => settings is null || MatchesOptionalString(settings.ReturnType, output.ReturnType);
}
