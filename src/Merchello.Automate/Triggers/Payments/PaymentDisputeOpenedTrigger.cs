using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Payments;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.PaymentDisputeOpened,
    "Payment Dispute Opened",
    Description = "Fires when a payment dispute or chargeback is opened on a Merchello payment.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-shield",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class PaymentDisputeOpenedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        PaymentDisputeOpenedTriggerSettings,
        PaymentDisputeOpenedTriggerOutput,
        MerchelloAutomatePaymentDisputeOpenedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomatePaymentDisputeOpenedNotification notification)
    {
        var output = new PaymentDisputeOpenedTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            PaymentId = notification.PaymentId,
            DisputeId = notification.DisputeId,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            Reason = notification.Reason,
            Amount = notification.Amount,
            CurrencyCode = notification.CurrencyCode,
            AmountInStoreCurrency = notification.AmountInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail
        };

        yield return CreateTriggerEvent(notification, output, notification.PaymentId, notification.DisputeId);
    }

    protected override bool CanHandle(PaymentDisputeOpenedTriggerOutput output, PaymentDisputeOpenedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias)
            && MatchesOptionalMinDecimal(settings.MinAmountInStoreCurrency, output.AmountInStoreCurrency);
    }
}
