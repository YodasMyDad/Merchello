using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Checkout;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.CheckoutRecoveryConverted,
    "Abandoned Checkout Converted",
    Description = "Fires when a recovered abandoned checkout successfully converts into a completed invoice.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-check",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class CheckoutRecoveryConvertedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        CheckoutRecoveryConvertedTriggerSettings,
        CheckoutRecoveryConvertedTriggerOutput,
        MerchelloAutomateCheckoutRecoveryConvertedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateCheckoutRecoveryConvertedNotification notification)
    {
        var output = new CheckoutRecoveryConvertedTriggerOutput
        {
            AbandonedCheckoutId = notification.AbandonedCheckoutId,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerEmail = notification.CustomerEmail,
            OrderTotal = notification.OrderTotal,
            CurrencyCode = notification.CurrencyCode,
            TotalInStoreCurrency = notification.TotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            OriginalAbandonmentDateUtc = notification.OriginalAbandonmentDateUtc,
            RecoveredDateUtc = notification.RecoveredDateUtc,
            ConvertedDateUtc = notification.ConvertedDateUtc,
            HoursToConversion = notification.HoursToConversion
        };

        yield return CreateTriggerEvent(notification, output, notification.AbandonedCheckoutId, notification.InvoiceId);
    }

    protected override bool CanHandle(
        CheckoutRecoveryConvertedTriggerOutput output,
        CheckoutRecoveryConvertedTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalString(settings.CurrencyCode, output.CurrencyCode)
            && MatchesOptionalMinDecimal(settings.MinOrderTotalInStoreCurrency, output.TotalInStoreCurrency));
}
