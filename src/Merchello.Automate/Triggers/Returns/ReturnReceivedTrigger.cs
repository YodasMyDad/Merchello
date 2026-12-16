using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Returns;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ReturnReceived,
    "Return Received",
    Description = "Fires when returned merchandise has been received and inspected.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-box",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class ReturnReceivedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ReturnReceivedTriggerSettings,
        ReturnReceivedTriggerOutput,
        MerchelloAutomateReturnReceivedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateReturnReceivedNotification notification)
    {
        var output = new ReturnReceivedTriggerOutput
        {
            ReturnId = notification.ReturnId,
            RmaNumber = notification.RmaNumber,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            ReturnType = notification.ReturnType,
            ReceivedQuantity = notification.ReceivedQuantity,
            RefundAmount = notification.RefundAmount,
            CurrencyCode = notification.CurrencyCode,
            DateReceivedUtc = notification.DateReceivedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.ReturnId, notification.DateReceivedUtc);
    }

    protected override bool CanHandle(ReturnReceivedTriggerOutput output, ReturnReceivedTriggerSettings? settings)
        => settings is null || MatchesOptionalString(settings.ReturnType, output.ReturnType);
}
