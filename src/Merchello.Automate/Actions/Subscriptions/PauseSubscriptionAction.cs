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
    MerchelloAutomateConstants.ActionAliases.PauseSubscription,
    "Pause Subscription",
    Description = "Pauses billing collection on a recurring Merchello subscription.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-pause",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class PauseSubscriptionAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<PauseSubscriptionActionSettings, PauseSubscriptionActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<PauseSubscriptionActionSettings>();
        if (!TryParseRequiredGuid(settings.SubscriptionId, nameof(settings.SubscriptionId), out var subscriptionId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInSubscriptionStoreScopeAsync(scope.ServiceProvider, context, subscriptionId, settings.StoreId, async () =>
        {
            var subscriptionService = scope.ServiceProvider.GetRequiredService<ISubscriptionService>();
            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await subscriptionService.PauseAsync(subscriptionId, null, cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to pause subscription {subscriptionId}.");
            }

            var sub = result.ResultObject;
            context.LogInfo($"Paused subscription {subscriptionId}.");
            return Success(new PauseSubscriptionActionOutput
            {
                SubscriptionId = sub.Id,
                Status = sub.Status.ToString(),
                IsPaused = sub.IsPaused
            });
        }, cancellationToken);
    }
}
