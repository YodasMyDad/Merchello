using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.GiftCards;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.GiftCardCreated,
    "Gift Card Created",
    Description = "Fires when a Merchello gift card is issued or purchased.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-gift",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Discounts.Read)]
public sealed class GiftCardCreatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        GiftCardCreatedTriggerSettings,
        GiftCardCreatedTriggerOutput,
        MerchelloAutomateGiftCardCreatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateGiftCardCreatedNotification notification)
    {
        var output = new GiftCardCreatedTriggerOutput
        {
            GiftCardId = notification.GiftCardId,
            MaskedCode = notification.MaskedCode,
            CardType = notification.CardType,
            Status = notification.Status,
            InitialBalance = notification.InitialBalance,
            CurrentBalance = notification.CurrentBalance,
            CurrencyCode = notification.CurrencyCode,
            PurchasedByCustomerId = notification.PurchasedByCustomerId,
            IssuedToCustomerId = notification.IssuedToCustomerId,
            RecipientEmail = notification.RecipientEmail,
            RecipientName = notification.RecipientName,
            ExpirationDateUtc = notification.ExpirationDateUtc,
            DateCreatedUtc = notification.DateCreatedUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.GiftCardId,
            notification.DateCreatedUtc);
    }

    protected override bool CanHandle(
        GiftCardCreatedTriggerOutput output,
        GiftCardCreatedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return (!settings.MinimumInitialBalance.HasValue || output.InitialBalance >= settings.MinimumInitialBalance.Value)
            && MatchesOptionalString(settings.CurrencyCode, output.CurrencyCode);
    }
}
