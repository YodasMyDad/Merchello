using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Payments;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.PaymentRefunded,
    "Payment Refunded",
    Description = "Fires when a full or partial refund is recorded on a Merchello payment.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-undo",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class PaymentRefundedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        PaymentRefundedTriggerSettings,
        PaymentRefundedTriggerOutput,
        MerchelloAutomatePaymentRefundedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomatePaymentRefundedNotification notification)
    {
        var output = new PaymentRefundedTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            OriginalPaymentId = notification.OriginalPaymentId,
            RefundPaymentId = notification.RefundPaymentId,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            RefundAmount = notification.RefundAmount,
            CurrencyCode = notification.CurrencyCode,
            RefundAmountInStoreCurrency = notification.RefundAmountInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            RefundReason = notification.RefundReason,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail
        };

        yield return CreateTriggerEvent(notification, output, notification.RefundPaymentId);
    }

    protected override bool CanHandle(PaymentRefundedTriggerOutput output, PaymentRefundedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias)
            && MatchesOptionalMinDecimal(settings.MinRefundAmountInStoreCurrency, output.RefundAmountInStoreCurrency);
    }
}
