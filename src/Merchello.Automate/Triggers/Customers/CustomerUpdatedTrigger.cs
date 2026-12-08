using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Customers;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.CustomerUpdated,
    "Customer Updated",
    Description = "Fires when a non-anonymized Merchello customer profile, tag list, or flag is saved.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-user",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Read)]
public sealed class CustomerUpdatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        CustomerUpdatedTriggerSettings,
        CustomerUpdatedTriggerOutput,
        MerchelloAutomateCustomerUpdatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateCustomerUpdatedNotification notification)
    {
        var output = new CustomerUpdatedTriggerOutput
        {
            CustomerId = notification.CustomerId,
            Email = notification.Email,
            FirstName = notification.FirstName,
            LastName = notification.LastName,
            Phone = notification.Phone,
            MemberKey = notification.MemberKey,
            AcceptsMarketing = notification.AcceptsMarketing,
            IsFlagged = notification.IsFlagged,
            HasAccountTerms = notification.HasAccountTerms,
            TaxExempt = notification.TaxExempt,
            Tags = notification.Tags,
            DateUpdatedUtc = notification.DateUpdatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.CustomerId, notification.DateUpdatedUtc);
    }

    protected override bool CanHandle(CustomerUpdatedTriggerOutput output, CustomerUpdatedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        if (!MatchesOptionalTriStateBool(settings.IsFlagged, output.IsFlagged) ||
            !MatchesOptionalTriStateBool(settings.AcceptsMarketing, output.AcceptsMarketing))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(settings.RequiredTag))
        {
            var requiredTag = settings.RequiredTag.Trim();
            return output.Tags.Any(t => string.Equals(t, requiredTag, StringComparison.OrdinalIgnoreCase));
        }

        return true;
    }
}
