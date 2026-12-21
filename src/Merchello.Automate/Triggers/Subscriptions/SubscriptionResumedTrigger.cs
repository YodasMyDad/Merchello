using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Subscriptions;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.SubscriptionResumed,
    "Subscription Resumed",
    Description = "Fires when a paused or scheduled-cancel recurring Merchello subscription resumes active billing.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-play",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class SubscriptionResumedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        SubscriptionResumedTriggerSettings,
        SubscriptionResumedTriggerOutput,
        MerchelloAutomateSubscriptionResumedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateSubscriptionResumedNotification notification)
    {
        var output = new SubscriptionResumedTriggerOutput
        {
            StoreId = notification.StoreId,
            StoreKey = notification.StoreKey,
            SubscriptionId = notification.SubscriptionId,
            CustomerId = notification.CustomerId,
            PlanName = notification.PlanName,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            NextBillingDateUtc = notification.NextBillingDateUtc,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.SubscriptionId, notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(SubscriptionResumedTriggerOutput output, SubscriptionResumedTriggerSettings? settings)
    {
        if (settings is null) return true;
        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias);
    }
}
