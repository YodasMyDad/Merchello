using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Subscriptions;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.SubscriptionPaused,
    "Subscription Paused",
    Description = "Fires when billing collection on a recurring Merchello subscription is paused.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-pause",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class SubscriptionPausedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        SubscriptionPausedTriggerSettings,
        SubscriptionPausedTriggerOutput,
        MerchelloAutomateSubscriptionPausedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateSubscriptionPausedNotification notification)
    {
        var output = new SubscriptionPausedTriggerOutput
        {
            StoreId = notification.StoreId,
            StoreKey = notification.StoreKey,
            SubscriptionId = notification.SubscriptionId,
            CustomerId = notification.CustomerId,
            PlanName = notification.PlanName,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            ResumeAtUtc = notification.ResumeAtUtc,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.SubscriptionId, notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(SubscriptionPausedTriggerOutput output, SubscriptionPausedTriggerSettings? settings)
    {
        if (settings is null) return true;
        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias);
    }
}
