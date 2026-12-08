using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.GiftCards;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.GiftCardRedeemed,
    "Gift Card Redeemed",
    Description = "Fires when funds are redeemed from a Merchello gift card.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-gift",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Discounts.Read)]
public sealed class GiftCardRedeemedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        GiftCardRedeemedTriggerSettings,
        GiftCardRedeemedTriggerOutput,
        MerchelloAutomateGiftCardRedeemedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateGiftCardRedeemedNotification notification)
    {
        var output = new GiftCardRedeemedTriggerOutput
        {
            GiftCardId = notification.GiftCardId,
            TransactionId = notification.TransactionId,
            MaskedCode = notification.MaskedCode,
            AmountRedeemed = notification.AmountRedeemed,
            BalanceAfter = notification.BalanceAfter,
            CurrencyCode = notification.CurrencyCode,
            Status = notification.Status,
            InvoiceId = notification.InvoiceId,
            IssuedToCustomerId = notification.IssuedToCustomerId,
            DateCreatedUtc = notification.DateCreatedUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.GiftCardId,
            notification.TransactionId,
            notification.DateCreatedUtc);
    }

    protected override bool CanHandle(
        GiftCardRedeemedTriggerOutput output,
        GiftCardRedeemedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        if (settings.OnlyWhenDepleted && output.BalanceAfter > 0m)
        {
            return false;
        }

        return !settings.MinimumAmount.HasValue || output.AmountRedeemed >= settings.MinimumAmount.Value;
    }
}
