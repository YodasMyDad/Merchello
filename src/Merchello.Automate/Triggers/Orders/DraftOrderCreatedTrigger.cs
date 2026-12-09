using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.DraftOrderCreated,
    "Draft Order Created",
    Description = "Fires when a merchant creates a new draft order or B2B quote.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-notepad",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class DraftOrderCreatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        DraftOrderCreatedTriggerSettings,
        DraftOrderCreatedTriggerOutput,
        MerchelloAutomateDraftOrderCreatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateDraftOrderCreatedNotification notification)
    {
        var output = new DraftOrderCreatedTriggerOutput
        {
            DraftOrderId = notification.DraftOrderId,
            DraftNumber = notification.DraftNumber,
            Status = notification.Status,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            Total = notification.Total,
            CurrencyCode = notification.CurrencyCode,
            ItemCount = notification.ItemCount,
            ReserveInventory = notification.ReserveInventory,
            DateCreatedUtc = notification.DateCreatedUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.DraftOrderId,
            notification.DateCreatedUtc);
    }

    protected override bool CanHandle(
        DraftOrderCreatedTriggerOutput output,
        DraftOrderCreatedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return (!settings.MinimumTotal.HasValue || output.Total >= settings.MinimumTotal.Value)
            && MatchesOptionalString(settings.CurrencyCode, output.CurrencyCode);
    }
}
