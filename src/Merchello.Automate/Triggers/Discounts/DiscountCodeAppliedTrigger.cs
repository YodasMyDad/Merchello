using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Discounts;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.DiscountCodeApplied,
    "Discount Code Applied",
    Description = "Fires when a discount code is applied to a customer's basket.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-voucher",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Discounts.Read)]
public sealed class DiscountCodeAppliedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        DiscountCodeAppliedTriggerSettings,
        DiscountCodeAppliedTriggerOutput,
        MerchelloAutomateDiscountCodeAppliedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateDiscountCodeAppliedNotification notification)
    {
        var output = new DiscountCodeAppliedTriggerOutput
        {
            BasketId = notification.BasketId,
            DiscountId = notification.DiscountId,
            DiscountName = notification.DiscountName,
            DiscountCode = notification.DiscountCode,
            ValueType = notification.ValueType,
            Value = notification.Value,
            CustomerId = notification.CustomerId,
            BasketTotal = notification.BasketTotal,
            CurrencyCode = notification.CurrencyCode,
            AppliedAtUtc = notification.AppliedAtUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.BasketId, notification.DiscountId, notification.AppliedAtUtc);
    }

    protected override bool CanHandle(DiscountCodeAppliedTriggerOutput output, DiscountCodeAppliedTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalString(settings.DiscountCode, output.DiscountCode)
            && MatchesOptionalGuid(settings.DiscountId, output.DiscountId));
}
