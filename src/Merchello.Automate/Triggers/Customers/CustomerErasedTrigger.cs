using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Customers;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.CustomerErased,
    "Customer Erased (GDPR)",
    Description = "Fires after GDPR customer erasure completes. Emits a strictly zero-PII payload safe for propagating deletion to downstream CRM/ESP systems.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-shield",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Read)]
public sealed class CustomerErasedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        CustomerErasedTriggerSettings,
        CustomerErasedTriggerOutput,
        MerchelloAutomateCustomerErasedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateCustomerErasedNotification notification)
    {
        var output = new CustomerErasedTriggerOutput
        {
            CustomerId = notification.CustomerId,
            AnonymizedAtUtc = notification.AnonymizedAtUtc,
            AnonymizedBy = notification.AnonymizedBy,
            LinkedMemberDeleted = notification.LinkedMemberDeleted,
            InvoicesPreservedAndScrubbed = notification.InvoicesPreservedAndScrubbed
        };

        yield return CreateTriggerEvent(notification, output, notification.CustomerId);
    }

    protected override bool CanHandle(CustomerErasedTriggerOutput output, CustomerErasedTriggerSettings? settings) =>
        settings is null || MatchesOptionalTriStateBool(settings.LinkedMemberDeleted, output.LinkedMemberDeleted);
}
