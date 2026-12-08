using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Payments;

[Action(
    MerchelloAutomateConstants.ActionAliases.VoidAuthorization,
    "Void Authorization",
    Description = "Voids and releases an uncaptured payment authorization. Requires Merchello:Automate:AllowFinancialMutations = true.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-block",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write, RequiresFinancialMutation = true)]
public sealed class VoidAuthorizationAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory,
    IMerchelloAutomateAuthorizer? authorizer = null)
    : MerchelloActionBase<VoidAuthorizationActionSettings, VoidAuthorizationActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<VoidAuthorizationActionSettings>();
        if (!TryParseRequiredGuid(settings.PaymentId, nameof(settings.PaymentId), out var paymentId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInPaymentStoreScopeAsync(scope.ServiceProvider, context, paymentId, async () =>
        {
            var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();

            var result = await paymentService.VoidAuthorizationAsync(
                new VoidPaymentParameters
                {
                    PaymentId = paymentId,
                    Reason = settings.Reason?.Trim(),
                    IsManualVoid = settings.IsManualVoid
                },
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to void authorization for payment {paymentId}.");
            }

            var payment = result.ResultObject;
            context.LogInfo($"Voided authorization for payment {payment.Id}.");
            return Success(new VoidAuthorizationActionOutput
            {
                PaymentId = payment.Id,
                InvoiceId = payment.InvoiceId,
                TransactionId = payment.TransactionId,
                Reason = settings.Reason?.Trim(),
                VoidedAtUtc = DateTime.UtcNow
            });
        }, cancellationToken, authorizer);
    }
}
