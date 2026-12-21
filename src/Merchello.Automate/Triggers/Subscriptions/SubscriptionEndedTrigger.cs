using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Subscriptions;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.SubscriptionEnded,
    "Subscription Ended",
    Description = "Fires when a recurring Merchello subscription reaches the end of its lifecycle.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-stop-alt",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class SubscriptionEndedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        SubscriptionEndedTriggerSettings,
        SubscriptionEndedTriggerOutput,
        MerchelloAutomateSubscriptionEndedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateSubscriptionEndedNotification notification)
    {
        var output = new SubscriptionEndedTriggerOutput
        {
            StoreId = notification.StoreId,
            StoreKey = notification.StoreKey,
            SubscriptionId = notification.SubscriptionId,
            CustomerId = notification.CustomerId,
            PlanName = notification.PlanName,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            EndedAtUtc = notification.EndedAtUtc,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.SubscriptionId, notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(SubscriptionEndedTriggerOutput output, SubscriptionEndedTriggerSettings? settings)
    {
        if (settings is null) return true;
        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias);
    }
}
