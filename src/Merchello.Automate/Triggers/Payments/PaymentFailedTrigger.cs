using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Payments;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.PaymentFailed,
    "Payment Failed",
    Description = "Fires when an asynchronous payment failure or cancellation is reported by a payment provider.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-alert",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class PaymentFailedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        PaymentFailedTriggerSettings,
        PaymentFailedTriggerOutput,
        MerchelloAutomatePaymentFailedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomatePaymentFailedNotification notification)
    {
        var output = new PaymentFailedTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            ProviderAlias = notification.ProviderAlias,
            TransactionId = notification.TransactionId,
            IsCancelled = notification.IsCancelled,
            Reason = notification.Reason,
            Amount = notification.Amount,
            CurrencyCode = notification.CurrencyCode,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.InvoiceId,
            notification.ProviderAlias,
            notification.TransactionId,
            notification.OccurredAtUtc);
    }

    protected override bool CanHandle(PaymentFailedTriggerOutput output, PaymentFailedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        if (settings.ExcludeCancelled && output.IsCancelled)
        {
            return false;
        }

        return MatchesOptionalString(settings.PaymentProviderAlias, output.ProviderAlias);
    }
}
