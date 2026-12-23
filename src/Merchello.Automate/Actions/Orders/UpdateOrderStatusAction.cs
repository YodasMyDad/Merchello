using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.UpdateOrderStatus,
    "Update Order Status",
    Description = "Transitions a Merchello order to a target lifecycle status (no-op if already in that status).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-sync",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class UpdateOrderStatusAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<UpdateOrderStatusActionSettings, UpdateOrderStatusActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<UpdateOrderStatusActionSettings>();
        if (!TryParseRequiredGuid(settings.OrderId, nameof(settings.OrderId), out var orderId, out var err))
        {
            return err!;
        }

        if (!Enum.TryParse<OrderStatus>(settings.NewStatus?.Trim(), ignoreCase: true, out var targetStatus))
        {
            return FailValidation($"'{settings.NewStatus}' is not a valid Merchello OrderStatus.");
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOrderStoreScopeAsync(scope.ServiceProvider, context, orderId, async () =>
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();

            var existing = await invoiceService.GetOrderWithDetailsAsync(orderId, cancellationToken);
            if (existing is null)
            {
                return FailValidation($"Order {orderId} was not found.");
            }

            var previousStatus = existing.Status;
            // Setting OnHold on a hold that would end by itself is a real change: it makes the hold last.
            var makesHoldLast = targetStatus == OrderStatus.OnHold && existing.IsOnTemporaryHold();
            if (previousStatus == targetStatus && !makesHoldLast)
            {
                context.LogInfo($"Order {orderId} is already in status '{targetStatus}'; skipped update.");
                return Success(new UpdateOrderStatusActionOutput
                {
                    OrderId = orderId,
                    PreviousStatus = previousStatus.ToString(),
                    NewStatus = targetStatus.ToString(),
                    Changed = false
                });
            }

            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await invoiceService.UpdateOrderStatusAsync(
                new UpdateOrderStatusParameters
                {
                    OrderId = orderId,
                    NewStatus = targetStatus,
                    Reason = string.IsNullOrWhiteSpace(settings.Reason)
                        ? $"Updated by {FormatActorName(context)}"
                        : settings.Reason.Trim()
                },
                cancellationToken);

            if (!result.Success)
            {
                return FailFromCrudResult(context, result, $"Failed to update status for order {orderId}.");
            }

            context.LogInfo(makesHoldLast
                ? $"Order {orderId} was on a temporary hold and now stays on hold until it is released."
                : $"Updated order {orderId} status from '{previousStatus}' to '{targetStatus}'.");
            return Success(new UpdateOrderStatusActionOutput
            {
                OrderId = orderId,
                PreviousStatus = previousStatus.ToString(),
                NewStatus = targetStatus.ToString(),
                Changed = true
            });
        }, cancellationToken);
    }
}
