using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.CreateDraftOrderPaymentLink,
    "Create Draft Order Payment Link",
    Description = "Generates an expiring hosted checkout payment link for a Merchello draft order.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-link",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class CreateDraftOrderPaymentLinkAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<CreateDraftOrderPaymentLinkActionSettings, CreateDraftOrderPaymentLinkActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<CreateDraftOrderPaymentLinkActionSettings>();
        if (!TryParseRequiredGuid(settings.DraftOrderId, nameof(settings.DraftOrderId), out var draftOrderId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInDraftOrderStoreScopeAsync(scope.ServiceProvider, context, draftOrderId, async () =>
        {
            var draftOrderService = scope.ServiceProvider.GetRequiredService<IDraftOrderService>();

            var draft = await draftOrderService.GetByIdAsync(draftOrderId, cancellationToken);
            if (draft is null)
            {
                return FailValidation($"Draft order '{draftOrderId}' was not found.");
            }

            var result = await draftOrderService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
            {
                DraftOrderId = draftOrderId,
                ExpiryMinutes = Math.Clamp(settings.ExpiresInHours, 1, 2160) * 60,
                BaseOriginUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim(),
                CustomLandingUrl = string.IsNullOrWhiteSpace(settings.LandingUrl) ? null : settings.LandingUrl.Trim()
            }, cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to generate payment link for draft order {draftOrderId}.");
            }

            context.LogInfo($"Generated payment link for draft order {draft.DraftNumber}.");
            foreach (var warning in result.ResultObject.Warnings)
            {
                context.LogWarning(warning);
            }

            return Success(new CreateDraftOrderPaymentLinkActionOutput
            {
                DraftOrderId = draft.Id,
                DraftNumber = draft.DraftNumber,
                PaymentLinkUrl = result.ResultObject.PaymentLinkUrl,
                ExpiresAtUtc = result.ResultObject.ExpiresAtUtc
            });
        }, cancellationToken);
    }
}
