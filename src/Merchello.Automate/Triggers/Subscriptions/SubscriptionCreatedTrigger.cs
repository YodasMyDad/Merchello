using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Subscriptions;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.SubscriptionCreated,
    "Subscription Created",
    Description = "Fires when a new recurring Merchello subscription is created.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-refresh",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class SubscriptionCreatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        SubscriptionCreatedTriggerSettings,
        SubscriptionCreatedTriggerOutput,
        MerchelloAutomateSubscriptionCreatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateSubscriptionCreatedNotification notification)
    {
        var output = new SubscriptionCreatedTriggerOutput
        {
            StoreId = notification.StoreId,
            StoreKey = notification.StoreKey,
            SubscriptionId = notification.SubscriptionId,
            CustomerId = notification.CustomerId,
            ProductId = notification.ProductId,
            PlanName = notification.PlanName,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            Status = notification.Status,
            BillingInterval = notification.BillingInterval,
            BillingIntervalCount = notification.BillingIntervalCount,
            Amount = notification.Amount,
            CurrencyCode = notification.CurrencyCode,
            Quantity = notification.Quantity,
            NextBillingDateUtc = notification.NextBillingDateUtc,
            DateCreatedUtc = notification.DateCreatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.SubscriptionId, notification.DateCreatedUtc);
    }

    protected override bool CanHandle(SubscriptionCreatedTriggerOutput output, SubscriptionCreatedTriggerSettings? settings)
    {
        if (settings is null) return true;
        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias)
            && MatchesOptionalString(settings.CurrencyCode, output.CurrencyCode);
    }
}
