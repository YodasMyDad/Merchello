using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Shared.Models;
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

        if (!TryParseOptionalEnum<OrderStatus>(settings.NewStatus, nameof(settings.NewStatus), out var parsedStatus, out var statusErr))
        {
            return statusErr!;
        }

        if (parsedStatus is not { } targetStatus)
        {
            return FailValidation("New status is required.");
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
            var reason = string.IsNullOrWhiteSpace(settings.Reason) ? null : settings.Reason.Trim();
            // Cancelling needs no check of the hold: its warnings are about sending the order out.
            var endsHold = previousStatus == OrderStatus.OnHold && targetStatus != OrderStatus.Cancelled;
            var failure = targetStatus == OrderStatus.OnHold
                ? await PlaceHoldAsync(scope.ServiceProvider, context, orderId, reason, cancellationToken)
                : !endsHold
                    ? await ChangeStatusAsync(invoiceService, context, existing, targetStatus, reason, cancellationToken)
                    : await FindHoldAsync(scope.ServiceProvider, existing, cancellationToken) is { } hold
                        ? await ReleaseHoldAsync(scope.ServiceProvider, context, hold, targetStatus, reason, settings.AcceptHoldWarnings, cancellationToken)
                        : FailValidation(
                            $"Order {orderId} stays on hold. Its hold cannot be checked, because the invoice is cancelled or the order changed just now.");
            if (failure is not null)
            {
                return failure;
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

    /// <summary>
    /// Why an order is held is for staff only, so it is kept with the hold and not sent as the reason for the status.
    /// </summary>
    private static async Task<ActionResult?> PlaceHoldAsync(
        IServiceProvider services,
        ActionContext context,
        Guid orderId,
        string? reason,
        CancellationToken cancellationToken)
    {
        var holdReason = reason ?? "Put on hold by an automation";
        var result = await services.GetRequiredService<IOrderHoldService>().PlaceAsync(
            new PlaceOrderHoldParameters
            {
                OrderId = orderId,
                Reason = holdReason.Length > OrderHoldService.MaxReasonLength
                    ? holdReason[..OrderHoldService.MaxReasonLength]
                    : holdReason,
                AuthorId = GetActorUserId(context),
                AuthorName = FormatActorName(context)
            },
            cancellationToken);

        return result is { Success: true, ResultObject: not null }
            ? null
            : FailUnchanged(context, result, orderId);
    }

    /// <summary>
    /// The hold of the order, or null when it cannot be released. That is so when the invoice is cancelled.
    /// </summary>
    private static async Task<OrderHold?> FindHoldAsync(
        IServiceProvider services,
        Order order,
        CancellationToken cancellationToken)
    {
        var holds = await services.GetRequiredService<IOrderHoldService>().GetHoldsAsync(order.InvoiceId, cancellationToken);
        return holds.FirstOrDefault(h => h.OrderId == order.Id);
    }

    /// <summary>
    /// Ends a hold as staff do in the Backoffice. A warning that the merchant did not accept in the settings of the
    /// action keeps the order on hold.
    /// </summary>
    private static async Task<ActionResult?> ReleaseHoldAsync(
        IServiceProvider services,
        ActionContext context,
        OrderHold hold,
        OrderStatus targetStatus,
        string? reason,
        bool acceptWarnings,
        CancellationToken cancellationToken)
    {
        if (hold.Warnings.Count > 0)
        {
            var warnings = string.Join(" ", hold.Warnings.Select(Describe));
            if (!acceptWarnings)
            {
                return FailValidation(
                    $"Order {hold.OrderId} stays on hold. {warnings} Check the order and release the hold in the Backoffice, or let this action release holds despite warnings.");
            }

            context.LogWarning($"Releasing the hold on order {hold.OrderId} despite: {warnings}");
        }

        var staffReason = reason ?? "Released by an automation";
        var result = await services.GetRequiredService<IOrderHoldService>().ReleaseAsync(
            new ReleaseOrderHoldParameters
            {
                OrderId = hold.OrderId,
                HoldVersion = hold.Version,
                AcknowledgedWarnings = hold.Warnings,
                NewStatus = targetStatus,
                Reason = staffReason.Length > OrderHoldService.MaxReasonLength
                    ? staffReason[..OrderHoldService.MaxReasonLength]
                    : staffReason,
                PublicReason = reason,
                AuthorId = GetActorUserId(context),
                AuthorName = FormatActorName(context)
            },
            cancellationToken);

        return result is { Success: true, ResultObject: not null }
            ? null
            : FailUnchanged(context, result, hold.OrderId);
    }

    private static string Describe(OrderHoldWarning warning) => warning switch
    {
        OrderHoldWarning.OpenDispute => "A payment is still disputed (OpenDispute).",
        OrderHoldWarning.NotFullyPaid => "The order is not paid in full (NotFullyPaid).",
        OrderHoldWarning.Refunded => "Money was paid back on this order (Refunded).",
        OrderHoldWarning.MissingStock => "There is not enough stock reserved for every item (MissingStock).",
        OrderHoldWarning.PendingPostPurchaseCharge => "A payment for an extra item is not settled yet (PendingPostPurchaseCharge).",
        OrderHoldWarning.PostPurchaseItemMissing => "The customer paid for an extra item that is not on the order (PostPurchaseItemMissing).",
        _ => $"The hold has a warning ({warning})."
    };

    /// <summary>
    /// The reason reaches customers, suppliers and webhooks, so only the merchant's own words are sent. Which automation
    /// made the change is noted for staff.
    /// </summary>
    private static async Task<ActionResult?> ChangeStatusAsync(
        IInvoiceService invoiceService,
        ActionContext context,
        Order order,
        OrderStatus targetStatus,
        string? reason,
        CancellationToken cancellationToken)
    {
        var result = await invoiceService.UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters
            {
                OrderId = order.Id,
                NewStatus = targetStatus,
                Reason = reason,
                // Without this, a hold that was placed a moment ago would end unseen.
                ExpectedCurrentStatus = order.Status
            },
            cancellationToken);
        if (result is not { Success: true, ResultObject: true })
        {
            return FailUnchanged(context, result, order.Id);
        }

        if (reason is null)
        {
            await AddStaffNoteAsync(invoiceService, context, order.InvoiceId, targetStatus);
        }

        return null;
    }

    /// <summary>
    /// The status has changed by now, so a failure here must not fail the step and make it run again.
    /// </summary>
    private static async Task AddStaffNoteAsync(
        IInvoiceService invoiceService,
        ActionContext context,
        Guid invoiceId,
        OrderStatus targetStatus)
    {
        try
        {
            await invoiceService.AddNoteAsync(
                new AddInvoiceNoteParameters
                {
                    InvoiceId = invoiceId,
                    Text = $"An automation changed the order status to {targetStatus.ToLabel()}.",
                    VisibleToCustomer = false,
                    AuthorId = GetActorUserId(context),
                    AuthorName = FormatActorName(context)
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            context.LogWarning($"The order status changed, but the timeline note could not be saved: {ex.Message}");
        }
    }

    /// <summary>
    /// The services also refuse with only a warning, for example when somebody else changed the order first.
    /// </summary>
    private static ActionResult FailUnchanged<T>(ActionContext context, CrudResult<T> result, Guid orderId)
    {
        var warning = result.Messages.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Message))?.Message;
        return FailFromCrudResult(context, result, warning ?? $"Failed to update status for order {orderId}.");
    }
}
