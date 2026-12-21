using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Returns;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ReturnRequested,
    "Return Requested",
    Description = "Fires when a customer or staff member submits a new Return Merchandise Authorization (RMA).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-undo",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class ReturnRequestedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ReturnRequestedTriggerSettings,
        ReturnRequestedTriggerOutput,
        MerchelloAutomateReturnRequestedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateReturnRequestedNotification notification)
    {
        var output = new ReturnRequestedTriggerOutput
        {
            ReturnId = notification.ReturnId,
            RmaNumber = notification.RmaNumber,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            ReturnType = notification.ReturnType,
            Status = notification.Status,
            RefundAmount = notification.RefundAmount,
            CurrencyCode = notification.CurrencyCode,
            ItemCount = notification.ItemCount,
            DateRequestedUtc = notification.DateRequestedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.ReturnId, notification.DateRequestedUtc);
    }

    protected override bool CanHandle(ReturnRequestedTriggerOutput output, ReturnRequestedTriggerSettings? settings)
        => settings is null || MatchesOptionalString(settings.ReturnType, output.ReturnType);
}
