using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Customers;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.CustomerCreated,
    "Customer Created",
    Description = "Fires when a new Merchello customer record is created.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-user",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Read)]
public sealed class CustomerCreatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        CustomerCreatedTriggerSettings,
        CustomerCreatedTriggerOutput,
        MerchelloAutomateCustomerCreatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateCustomerCreatedNotification notification)
    {
        var output = new CustomerCreatedTriggerOutput
        {
            CustomerId = notification.CustomerId,
            Email = notification.Email,
            FirstName = notification.FirstName,
            LastName = notification.LastName,
            Phone = notification.Phone,
            MemberKey = notification.MemberKey,
            AcceptsMarketing = notification.AcceptsMarketing,
            HasAccountTerms = notification.HasAccountTerms,
            Tags = notification.Tags,
            DateCreatedUtc = notification.DateCreatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.CustomerId);
    }

    protected override bool CanHandle(CustomerCreatedTriggerOutput output, CustomerCreatedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalTriStateBool(settings.AcceptsMarketing, output.AcceptsMarketing)
            && MatchesOptionalTriStateBool(settings.HasMemberAccount, output.HasMemberAccount);
    }
}
