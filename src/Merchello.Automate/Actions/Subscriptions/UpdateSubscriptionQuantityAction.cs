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
    MerchelloAutomateConstants.ActionAliases.UpdateSubscriptionQuantity,
    "Update Subscription Quantity",
    Description = "Updates the billed quantity on an active or trialing recurring Merchello subscription.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-calculator",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class UpdateSubscriptionQuantityAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<UpdateSubscriptionQuantityActionSettings, UpdateSubscriptionQuantityActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<UpdateSubscriptionQuantityActionSettings>();
        if (!TryParseRequiredGuid(settings.SubscriptionId, nameof(settings.SubscriptionId), out var subscriptionId, out var err))
        {
            return err!;
        }

        if (!TryParseOptionalInt(settings.Quantity, nameof(settings.Quantity), out var quantity, out var quantityErr))
        {
            return quantityErr!;
        }

        if (quantity is not (>= 1 and <= 10000))
        {
            return FailValidation("Quantity must be a whole number from 1 to 10000.");
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInSubscriptionStoreScopeAsync(scope.ServiceProvider, context, subscriptionId, settings.StoreId, async () =>
        {
            var subscriptionService = scope.ServiceProvider.GetRequiredService<ISubscriptionService>();
            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await subscriptionService.UpdateQuantityAsync(subscriptionId, quantity.Value, cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to update quantity for subscription {subscriptionId}.");
            }

            var sub = result.ResultObject;
            context.LogInfo($"Updated subscription {subscriptionId} quantity to {sub.Quantity}.");
            return Success(new UpdateSubscriptionQuantityActionOutput
            {
                SubscriptionId = sub.Id,
                Quantity = sub.Quantity,
                Status = sub.Status.ToString()
            });
        }, cancellationToken);
    }
}
