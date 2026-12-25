using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.InvoiceCancelled,
    "Invoice Cancelled",
    Description = "Fires when a Merchello invoice and its unfulfilled orders are cancelled.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-delete",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class InvoiceCancelledTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        InvoiceCancelledTriggerSettings,
        InvoiceCancelledTriggerOutput,
        MerchelloAutomateInvoiceCancelledNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateInvoiceCancelledNotification notification)
    {
        var output = new InvoiceCancelledTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            Reason = notification.Reason,
            CancelledOrderCount = notification.CancelledOrderCount,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            Total = notification.Total,
            CurrencyCode = notification.CurrencyCode,
            TotalInStoreCurrency = notification.TotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode
        };

        yield return CreateTriggerEvent(notification, output, notification.InvoiceId, notification.EventId);
    }

    protected override bool CanHandle(InvoiceCancelledTriggerOutput output, InvoiceCancelledTriggerSettings? settings) =>
        settings is null || MatchesOptionalMinDecimal(settings.MinTotalInStoreCurrency, output.TotalInStoreCurrency);
}
