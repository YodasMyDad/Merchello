using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Subscriptions;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.SubscriptionPaymentFailed,
    "Subscription Payment Failed",
    Description = "Fires when a recurring Merchello subscription payment fails (dunning event).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-alert",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class SubscriptionPaymentFailedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        SubscriptionPaymentFailedTriggerSettings,
        SubscriptionPaymentFailedTriggerOutput,
        MerchelloAutomateSubscriptionPaymentFailedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateSubscriptionPaymentFailedNotification notification)
    {
        var output = new SubscriptionPaymentFailedTriggerOutput
        {
            StoreId = notification.StoreId,
            StoreKey = notification.StoreKey,
            SubscriptionId = notification.SubscriptionId,
            CustomerId = notification.CustomerId,
            PlanName = notification.PlanName,
            PaymentProviderAlias = notification.PaymentProviderAlias,
            Status = notification.Status,
            FailureReason = notification.FailureReason,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.SubscriptionId, notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(SubscriptionPaymentFailedTriggerOutput output, SubscriptionPaymentFailedTriggerSettings? settings)
    {
        if (settings is null) return true;
        return MatchesOptionalString(settings.PaymentProviderAlias, output.PaymentProviderAlias);
    }
}
