using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Discounts;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.DiscountStatusChanged,
    "Discount Status Changed",
    Description = "Fires when a Merchello discount transitions between statuses (for example, Scheduled to Active or Active to Expired).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-voucher",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Discounts.Read)]
public sealed class DiscountStatusChangedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        DiscountStatusChangedTriggerSettings,
        DiscountStatusChangedTriggerOutput,
        MerchelloAutomateDiscountStatusChangedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateDiscountStatusChangedNotification notification)
    {
        var output = new DiscountStatusChangedTriggerOutput
        {
            DiscountId = notification.DiscountId,
            DiscountName = notification.DiscountName,
            DiscountCode = notification.DiscountCode,
            OldStatus = notification.OldStatus,
            NewStatus = notification.NewStatus,
            StartsAtUtc = notification.StartsAtUtc,
            EndsAtUtc = notification.EndsAtUtc,
            ChangedAtUtc = notification.ChangedAtUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.DiscountId,
            notification.OldStatus,
            notification.NewStatus,
            notification.ChangedAtUtc);
    }

    protected override bool CanHandle(DiscountStatusChangedTriggerOutput output, DiscountStatusChangedTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalString(settings.FromStatus, output.OldStatus)
            && MatchesOptionalString(settings.ToStatus, output.NewStatus));
}
