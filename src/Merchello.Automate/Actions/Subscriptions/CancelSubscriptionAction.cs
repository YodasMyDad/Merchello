using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Subscriptions;

[Action(
    MerchelloAutomateConstants.ActionAliases.CancelSubscription,
    "Cancel Subscription",
    Description = "Cancels a recurring Merchello subscription immediately or at period end.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-block",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class CancelSubscriptionAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<CancelSubscriptionActionSettings, CancelSubscriptionActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<CancelSubscriptionActionSettings>();
        if (!TryParseRequiredGuid(settings.SubscriptionId, nameof(settings.SubscriptionId), out var subscriptionId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInSubscriptionStoreScopeAsync(scope.ServiceProvider, context, subscriptionId, settings.StoreId, async () =>
        {
            var subscriptionService = scope.ServiceProvider.GetRequiredService<ISubscriptionService>();
            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await subscriptionService.CancelAsync(
                subscriptionId,
                settings.CancelAtPeriodEnd,
                // The customer and the payment provider receive the reason, so only the merchant's own words are sent.
                string.IsNullOrWhiteSpace(settings.Reason) ? null : settings.Reason.Trim(),
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to cancel subscription {subscriptionId}.");
            }

            var sub = result.ResultObject;
            context.LogInfo($"Cancelled subscription {subscriptionId} (atPeriodEnd={sub.CancelAtPeriodEnd}).");
            return Success(new CancelSubscriptionActionOutput
            {
                SubscriptionId = sub.Id,
                Status = sub.Status.ToString(),
                CancelAtPeriodEnd = sub.CancelAtPeriodEnd
            });
        }, cancellationToken);
    }
}
