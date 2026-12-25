using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.SetOrderCustomStatus,
    "Set Order Custom Status",
    Description = "Assigns or clears a merchant-defined custom sub-status on a Merchello order.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-tag",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class SetOrderCustomStatusAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<SetOrderCustomStatusActionSettings, SetOrderCustomStatusActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<SetOrderCustomStatusActionSettings>();
        if (!TryParseRequiredGuid(settings.OrderId, nameof(settings.OrderId), out var orderId, out var err))
        {
            return err!;
        }

        Guid? targetStatusId = null;
        string? targetAlias = null;
        if (!string.IsNullOrWhiteSpace(settings.CustomStatusAliasOrId))
        {
            var trimmed = settings.CustomStatusAliasOrId.Trim();
            if (Guid.TryParse(trimmed, out var parsedId))
            {
                targetStatusId = parsedId;
            }
            else
            {
                targetAlias = trimmed;
            }
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOrderStoreScopeAsync(scope.ServiceProvider, context, orderId, async () =>
        {
            var customOrderStatusService = scope.ServiceProvider.GetRequiredService<ICustomOrderStatusService>();

            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await customOrderStatusService.AssignToOrderAsync(
                new AssignCustomOrderStatusParameters
                {
                    OrderId = orderId,
                    CustomOrderStatusId = targetStatusId,
                    CustomOrderStatusAlias = targetAlias,
                    // The reason in the notification goes to webhooks. These words are for staff.
                    StaffReason = string.IsNullOrWhiteSpace(settings.Reason)
                        ? $"Updated by {FormatActorName(context)}"
                        : settings.Reason.Trim(),
                    SyncMappedOrderStatus = settings.SyncMappedOrderStatus
                },
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to assign custom status for order {orderId}.");
            }

            var updatedOrder = result.ResultObject;
            var stayedOnHold = updatedOrder.IsHeldDespiteCustomStatus();
            if (stayedOnHold)
            {
                context.LogWarning(
                    $"Order {orderId} is on hold and stays on hold until somebody releases it. Only its custom status changed.");
            }

            context.LogInfo(
                $"Assigned custom status '{updatedOrder.CustomOrderStatus?.Alias ?? "(none)"}' on order {orderId}.");

            return Success(new SetOrderCustomStatusActionOutput
            {
                OrderId = updatedOrder.Id,
                CoreOrderStatus = updatedOrder.Status.ToString(),
                CustomOrderStatusId = updatedOrder.CustomOrderStatusId,
                CustomOrderStatusAlias = updatedOrder.CustomOrderStatus?.Alias,
                CustomOrderStatusName = updatedOrder.CustomOrderStatus?.Name,
                OrderStayedOnHold = stayedOnHold
            });
        }, cancellationToken);
    }
}
