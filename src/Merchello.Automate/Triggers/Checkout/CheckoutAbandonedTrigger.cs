using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Checkout;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.CheckoutAbandoned,
    "Checkout Abandoned",
    Description = "Fires when an abandoned checkout is detected or reaches a scheduled recovery sequence stage (First, Reminder, Final).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-shopping-basket-alt",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class CheckoutAbandonedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        CheckoutAbandonedTriggerSettings,
        CheckoutAbandonedTriggerOutput,
        MerchelloAutomateCheckoutAbandonedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateCheckoutAbandonedNotification notification)
    {
        var output = new CheckoutAbandonedTriggerOutput
        {
            AbandonedCheckoutId = notification.AbandonedCheckoutId,
            BasketId = notification.BasketId,
            Stage = notification.Stage,
            EmailSequenceNumber = notification.EmailSequenceNumber,
            CustomerEmail = notification.CustomerEmail,
            CustomerName = notification.CustomerName,
            BasketTotal = notification.BasketTotal,
            CurrencyCode = notification.CurrencyCode,
            BasketTotalInStoreCurrency = notification.BasketTotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            FormattedTotal = notification.FormattedTotal,
            ItemCount = notification.ItemCount,
            RecoveryLink = notification.RecoveryLink
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.AbandonedCheckoutId,
            notification.Stage,
            notification.EmailSequenceNumber);
    }

    protected override bool CanHandle(CheckoutAbandonedTriggerOutput output, CheckoutAbandonedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.Stage, output.Stage)
            && MatchesOptionalMinDecimal(settings.MinBasketTotalInStoreCurrency, output.BasketTotalInStoreCurrency)
            && MatchesOptionalString(settings.CurrencyCode, output.CurrencyCode);
    }
}
