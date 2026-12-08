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
    MerchelloAutomateConstants.ActionAliases.CapturePayment,
    "Capture Payment",
    Description = "Captures a full or partial authorized payment. Requires Merchello:Automate:AllowFinancialMutations = true.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-coin-dollar",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write, RequiresFinancialMutation = true)]
public sealed class CapturePaymentAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory,
    IMerchelloAutomateAuthorizer? authorizer = null)
    : MerchelloActionBase<CapturePaymentActionSettings, CapturePaymentActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<CapturePaymentActionSettings>();
        if (!TryParseRequiredGuid(settings.PaymentId, nameof(settings.PaymentId), out var paymentId, out var err))
        {
            return err!;
        }

        if (settings.Amount.HasValue && settings.Amount.Value <= 0)
        {
            return FailValidation("Capture amount must be greater than zero when provided.");
        }

        var idempotencyKey = !string.IsNullOrWhiteSpace(settings.IdempotencyKey)
            ? settings.IdempotencyKey.Trim()
            : $"automate-capture-{context.RunId:N}-{context.StepId:N}";

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInPaymentStoreScopeAsync(scope.ServiceProvider, context, paymentId, async () =>
        {
            var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();

            var result = await paymentService.CapturePaymentAsync(
                new CapturePaymentParameters
                {
                    PaymentId = paymentId,
                    Amount = settings.Amount,
                    IsManualCapture = settings.IsManualCapture,
                    IdempotencyKey = idempotencyKey
                },
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to capture payment {paymentId}.");
            }

            var payment = result.ResultObject;
            context.LogInfo($"Captured payment {payment.Id} ({payment.Amount} {payment.CurrencyCode}).");
            return Success(new CapturePaymentActionOutput
            {
                PaymentId = payment.Id,
                InvoiceId = payment.InvoiceId,
                Amount = payment.Amount,
                CurrencyCode = payment.CurrencyCode ?? string.Empty,
                AmountInStoreCurrency = payment.AmountInStoreCurrency,
                StoreCurrencyCode = payment.Invoice?.StoreCurrencyCode,
                TransactionId = payment.TransactionId,
                PaymentSuccess = payment.PaymentSuccess,
                DateCreatedUtc = payment.DateCreated
            });
        }, cancellationToken, authorizer);
    }
}
