using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Fulfilment;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.FulfilmentSubmissionFailed,
    "Fulfilment Submission Failed",
    Description = "Fires when submitting an order to a 3PL or fulfilment provider fails after max retries.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-alert",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class FulfilmentSubmissionFailedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        FulfilmentSubmissionFailedTriggerSettings,
        FulfilmentSubmissionFailedTriggerOutput,
        MerchelloAutomateFulfilmentSubmissionFailedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateFulfilmentSubmissionFailedNotification notification)
    {
        var output = new FulfilmentSubmissionFailedTriggerOutput
        {
            OrderId = notification.OrderId,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            ProviderKey = notification.ProviderKey,
            ProviderName = notification.ProviderName,
            ErrorMessage = notification.ErrorMessage,
            RetryCount = notification.RetryCount
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.OrderId,
            notification.ProviderKey,
            notification.RetryCount,
            notification.EventId);
    }

    protected override bool CanHandle(
        FulfilmentSubmissionFailedTriggerOutput output,
        FulfilmentSubmissionFailedTriggerSettings? settings) =>
        settings is null || MatchesOptionalString(settings.ProviderKey, output.ProviderKey);
}
