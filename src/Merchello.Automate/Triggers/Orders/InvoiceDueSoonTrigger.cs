using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.InvoiceDueSoon,
    "Invoice Due Soon",
    Description = "Fires when an unpaid account-terms invoice is approaching its payment due date.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-alarm-clock",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class InvoiceDueSoonTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        InvoiceDueSoonTriggerSettings,
        InvoiceDueSoonTriggerOutput,
        MerchelloAutomateInvoiceDueSoonNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateInvoiceDueSoonNotification notification)
    {
        var output = new InvoiceDueSoonTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            DaysUntilDue = notification.DaysUntilDue,
            DueDateUtc = notification.DueDateUtc,
            BalanceDue = notification.BalanceDue,
            CurrencyCode = notification.CurrencyCode,
            BalanceDueInStoreCurrency = notification.BalanceDueInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail
        };

        yield return CreateTriggerEvent(notification, output, notification.InvoiceId, notification.DaysUntilDue);
    }

    protected override bool CanHandle(InvoiceDueSoonTriggerOutput output, InvoiceDueSoonTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalMaxInt(settings.MaxDaysUntilDue, output.DaysUntilDue)
            && MatchesOptionalMinDecimal(settings.MinBalanceDueInStoreCurrency, output.BalanceDueInStoreCurrency));
}
