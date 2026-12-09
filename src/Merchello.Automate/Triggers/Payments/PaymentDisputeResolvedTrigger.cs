using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Payments;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.PaymentDisputeResolved,
    "Payment Dispute Resolved",
    Description = "Fires when a payment chargeback or dispute is resolved by the payment provider.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-shield",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class PaymentDisputeResolvedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        PaymentDisputeResolvedTriggerSettings,
        PaymentDisputeResolvedTriggerOutput,
        MerchelloAutomatePaymentDisputeResolvedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomatePaymentDisputeResolvedNotification notification)
    {
        var output = new PaymentDisputeResolvedTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            PaymentId = notification.PaymentId,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            DisputeId = notification.DisputeId,
            Outcome = notification.Outcome,
            Amount = notification.Amount,
            CurrencyCode = notification.CurrencyCode,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            ResolvedAtUtc = notification.ResolvedAtUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.PaymentId, notification.DisputeId, notification.Outcome);
    }

    protected override bool CanHandle(
        PaymentDisputeResolvedTriggerOutput output,
        PaymentDisputeResolvedTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias)
            && MatchesOptionalString(settings.Outcome, output.Outcome));
}
