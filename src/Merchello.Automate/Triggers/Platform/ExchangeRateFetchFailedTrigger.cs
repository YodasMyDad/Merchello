using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Platform;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ExchangeRateFetchFailed,
    "Exchange Rate Fetch Failed",
    Description = "Fires when a scheduled currency exchange-rate refresh fails, supporting consecutive-failure escalation thresholds.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-alert",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Settings.Read)]
public sealed class ExchangeRateFetchFailedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ExchangeRateFetchFailedTriggerSettings,
        ExchangeRateFetchFailedTriggerOutput,
        MerchelloAutomateExchangeRateFetchFailedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateExchangeRateFetchFailedNotification notification)
    {
        var output = new ExchangeRateFetchFailedTriggerOutput
        {
            ProviderAlias = notification.ProviderAlias,
            BaseCurrency = notification.BaseCurrency,
            ErrorMessage = notification.ErrorMessage,
            ConsecutiveFailureCount = notification.ConsecutiveFailureCount,
            OccurredAtUtc = notification.OccurredAtUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.ProviderAlias,
            notification.BaseCurrency,
            notification.ConsecutiveFailureCount);
    }

    protected override bool CanHandle(
        ExchangeRateFetchFailedTriggerOutput output,
        ExchangeRateFetchFailedTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalString(settings.ProviderAlias, output.ProviderAlias)
            && MatchesOptionalMinInt(settings.MinConsecutiveFailures, output.ConsecutiveFailureCount));
}
