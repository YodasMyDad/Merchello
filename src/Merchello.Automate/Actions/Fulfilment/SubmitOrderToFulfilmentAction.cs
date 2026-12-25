using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.StepTypes;

namespace Merchello.Automate.Actions.Fulfilment;

[Action(
    MerchelloAutomateConstants.ActionAliases.SubmitOrderToFulfilment,
    "Submit / Retry Fulfilment",
    Description = "Submits a Merchello order to its configured 3PL or Supplier Direct fulfilment provider (supports ExplicitRelease) or retries a failed submission.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-truck",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Fulfil)]
public sealed class SubmitOrderToFulfilmentAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<SubmitOrderToFulfilmentActionSettings, SubmitOrderToFulfilmentActionOutput>(infrastructure, serviceScopeFactory)
{
    public override IReadOnlyList<StepOutcome> GetOutcomes() =>
    [
        new(MerchelloAutomateConstants.Outcomes.Submitted, "Submitted") { IsDefault = true },
        new(MerchelloAutomateConstants.Outcomes.Failed, "Failed")
    ];

    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<SubmitOrderToFulfilmentActionSettings>();
        if (!TryParseRequiredGuid(settings.OrderId, nameof(settings.OrderId), out var orderId, out var err))
        {
            return err!;
        }

        if (!TryParseChoice(settings.Mode, nameof(settings.Mode), "Submit", "Retry", out var isRetry, out var isRetryErr))
        {
            return isRetryErr!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOrderStoreScopeAsync(scope.ServiceProvider, context, orderId, async () =>
        {
            var submissionService = scope.ServiceProvider.GetRequiredService<IFulfilmentSubmissionService>();

            var result = isRetry
                ? await submissionService.RetryOrderAsync(
                    new RetryFulfilmentOrderParameters { OrderId = orderId, IsAutomatic = true }, cancellationToken)
                : await submissionService.SubmitOrderAsync(
                    new SubmitFulfilmentOrderParameters
                    {
                        OrderId = orderId,
                        Source = FulfilmentSubmissionSource.ExplicitRelease,
                        RequirePaidInvoice = settings.RequirePaidInvoice,
                        IsAutomatic = true
                    },
                    cancellationToken);

            if (!result.Success)
            {
                var error = string.Join(
                    "; ",
                    result.Messages
                        .Where(m => m.ResultMessageType == ResultMessageType.Error && !string.IsNullOrWhiteSpace(m.Message))
                        .Select(m => m.Message!));
                if (string.IsNullOrWhiteSpace(error))
                {
                    error = $"Fulfilment submission failed for order {orderId}.";
                }

                context.LogWarning(error);
                return SuccessWithOutcome(
                    MerchelloAutomateConstants.Outcomes.Failed,
                    new SubmitOrderToFulfilmentActionOutput
                    {
                        OrderId = orderId,
                        Submitted = false,
                        Mode = isRetry ? "Retry" : "Submit",
                        OrderStatus = result.ResultObject?.Status.ToString(),
                        ErrorMessage = error
                    });
            }

            var order = result.ResultObject;
            context.LogInfo($"Fulfilment {(isRetry ? "retry" : "submission")} succeeded for order {orderId} (ref: {order?.FulfilmentProviderReference}).");
            return SuccessWithOutcome(
                MerchelloAutomateConstants.Outcomes.Submitted,
                new SubmitOrderToFulfilmentActionOutput
                {
                    OrderId = orderId,
                    Submitted = true,
                    Mode = isRetry ? "Retry" : "Submit",
                    ProviderReference = order?.FulfilmentProviderReference,
                    OrderStatus = order?.Status.ToString()
                });
        }, cancellationToken);
    }
}
