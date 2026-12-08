using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Subscriptions;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.SubscriptionRenewed,
    "Subscription Renewed",
    Description = "Fires when a recurring Merchello subscription renews and generates a renewal invoice.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-refresh",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class SubscriptionRenewedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        SubscriptionRenewedTriggerSettings,
        SubscriptionRenewedTriggerOutput,
        MerchelloAutomateSubscriptionRenewedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateSubscriptionRenewedNotification notification)
    {
        var output = new SubscriptionRenewedTriggerOutput
        {
            StoreId = notification.StoreId,
            StoreKey = notification.StoreKey,
            SubscriptionId = notification.SubscriptionId,
            CustomerId = notification.CustomerId,
            RenewalInvoiceId = notification.RenewalInvoiceId,
            RenewalInvoiceNumber = notification.RenewalInvoiceNumber,
            PlanName = notification.PlanName,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            Amount = notification.Amount,
            CurrencyCode = notification.CurrencyCode,
            NextBillingDateUtc = notification.NextBillingDateUtc,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.SubscriptionId, notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(SubscriptionRenewedTriggerOutput output, SubscriptionRenewedTriggerSettings? settings)
    {
        if (settings is null) return true;
        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias);
    }
}
