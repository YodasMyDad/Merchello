using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.InvoiceOverdue,
    "Invoice Overdue",
    Description = "Fires when an invoice passes its payment due date and an overdue reminder triggers.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-alarm-clock",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class InvoiceOverdueTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        InvoiceOverdueTriggerSettings,
        InvoiceOverdueTriggerOutput,
        MerchelloAutomateInvoiceOverdueNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateInvoiceOverdueNotification notification)
    {
        var output = new InvoiceOverdueTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            DaysOverdue = notification.DaysOverdue,
            ReminderNumber = notification.ReminderNumber,
            DueDateUtc = notification.DueDateUtc,
            BalanceDue = notification.BalanceDue,
            CurrencyCode = notification.CurrencyCode,
            BalanceDueInStoreCurrency = notification.BalanceDueInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail
        };

        yield return CreateTriggerEvent(notification, output, notification.InvoiceId, notification.ReminderNumber);
    }

    protected override bool CanHandle(InvoiceOverdueTriggerOutput output, InvoiceOverdueTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalMinInt(settings.MinDaysOverdue, output.DaysOverdue)
            && (!settings.ReminderNumber.HasValue || settings.ReminderNumber.Value == output.ReminderNumber);
    }
}
