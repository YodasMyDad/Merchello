using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.DraftOrderConverted,
    "Draft Order Converted",
    Description = "Fires when a draft order or B2B quote is converted into a live Merchello invoice and order.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-notepad",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class DraftOrderConvertedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        DraftOrderConvertedTriggerSettings,
        DraftOrderConvertedTriggerOutput,
        MerchelloAutomateDraftOrderConvertedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateDraftOrderConvertedNotification notification)
    {
        var output = new DraftOrderConvertedTriggerOutput
        {
            DraftOrderId = notification.DraftOrderId,
            DraftNumber = notification.DraftNumber,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            Total = notification.Total,
            CurrencyCode = notification.CurrencyCode,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.DraftOrderId,
            notification.InvoiceId,
            notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(
        DraftOrderConvertedTriggerOutput output,
        DraftOrderConvertedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return !settings.MinimumTotal.HasValue || output.Total >= settings.MinimumTotal.Value;
    }
}
