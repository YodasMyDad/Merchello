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
    MerchelloAutomateConstants.ActionAliases.ResumeSubscription,
    "Resume Subscription",
    Description = "Resumes a paused or scheduled-cancel recurring Merchello subscription.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-play",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class ResumeSubscriptionAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<ResumeSubscriptionActionSettings, ResumeSubscriptionActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<ResumeSubscriptionActionSettings>();
        if (!TryParseRequiredGuid(settings.SubscriptionId, nameof(settings.SubscriptionId), out var subscriptionId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInSubscriptionStoreScopeAsync(scope.ServiceProvider, context, subscriptionId, settings.StoreId, async () =>
        {
            var subscriptionService = scope.ServiceProvider.GetRequiredService<ISubscriptionService>();
            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await subscriptionService.ResumeAsync(subscriptionId, cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to resume subscription {subscriptionId}.");
            }

            var sub = result.ResultObject;
            context.LogInfo($"Resumed subscription {subscriptionId}.");
            return Success(new ResumeSubscriptionActionOutput
            {
                SubscriptionId = sub.Id,
                Status = sub.Status.ToString(),
                IsPaused = sub.IsPaused,
                CancelAtPeriodEnd = sub.CancelAtPeriodEnd
            });
        }, cancellationToken);
    }
}
