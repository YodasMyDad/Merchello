using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Checkout;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.CheckoutRecovered,
    "Checkout Recovered",
    Description = "Fires when a customer returns to their abandoned basket via a recovery link.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-shopping-basket-alt-2",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class CheckoutRecoveredTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        CheckoutRecoveredTriggerSettings,
        CheckoutRecoveredTriggerOutput,
        MerchelloAutomateCheckoutRecoveredNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateCheckoutRecoveredNotification notification)
    {
        var output = new CheckoutRecoveredTriggerOutput
        {
            AbandonedCheckoutId = notification.AbandonedCheckoutId,
            BasketId = notification.BasketId,
            CustomerEmail = notification.CustomerEmail,
            BasketTotal = notification.BasketTotal,
            CurrencyCode = notification.CurrencyCode,
            OriginalAbandonmentDateUtc = notification.OriginalAbandonmentDateUtc,
            RecoveredDateUtc = notification.RecoveredDateUtc,
            HoursToRecovery = notification.HoursToRecovery
        };

        yield return CreateTriggerEvent(notification, output, notification.AbandonedCheckoutId, notification.RecoveredDateUtc);
    }

    protected override bool CanHandle(CheckoutRecoveredTriggerOutput output, CheckoutRecoveredTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalString(settings.CurrencyCode, output.CurrencyCode)
            && MatchesOptionalMinDecimal(settings.MinBasketTotal, output.BasketTotal));
}
