using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Payments;

[Action(
    MerchelloAutomateConstants.ActionAliases.ProcessRefund,
    "Process Refund",
    Description = "Processes a full or partial payment refund. Enforces Merchello:Automate:AllowFinancialMutations = true, Merchello.Payments.Refund, and the Workspace Service Account's store-currency refund cap.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-undo",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Payments.Refund, RequiresFinancialMutation = true)]
public sealed class ProcessRefundAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory,
    IMerchelloAutomateAuthorizer authorizer)
    : MerchelloActionBase<ProcessRefundActionSettings, ProcessRefundActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<ProcessRefundActionSettings>();
        if (!TryParseRequiredGuid(settings.PaymentId, nameof(settings.PaymentId), out var paymentId, out var err))
        {
            return err!;
        }

        if (string.IsNullOrWhiteSpace(settings.Reason))
        {
            return FailValidation("A refund reason is required.");
        }

        if (settings.Amount.HasValue && settings.Amount.Value <= 0)
        {
            return FailValidation("Refund amount must be greater than zero when provided.");
        }

        var idempotencyKey = !string.IsNullOrWhiteSpace(settings.IdempotencyKey)
            ? settings.IdempotencyKey.Trim()
            : $"automate-refund-{context.RunId:N}-{context.StepId:N}";

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInPaymentStoreScopeAsync(scope.ServiceProvider, context, paymentId, async () =>
        {
            var refundDecision = await authorizer.AuthorizeRefundAsync(
                context,
                paymentId,
                settings.Amount,
                cancellationToken);

            if (!refundDecision.IsAllowed)
            {
                var denialReason = refundDecision.DenialReason
                    ?? "Workspace Service Account refund cap or permission denied this refund.";
                context.LogError(denialReason);
                return ActionResult.Failed(
                    new UnauthorizedAccessException(denialReason),
                    StepRunErrorCategory.Authentication);
            }

            if (refundDecision.AllowedByAuditMode)
            {
                context.LogWarning(
                    $"Refund exceeded configured cap but proceeded because Merchello refund authorization is in AuditOnly mode: {refundDecision.DenialReason}");
            }

            var serviceAccount = await authorizer.ResolveServiceAccountAsync(context, cancellationToken);
            var paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();

            var reason = settings.Reason.Trim();
            CrudResult<Payment> result;
            if (settings.IsManualRefund)
            {
                decimal manualAmount;
                if (settings.Amount.HasValue)
                {
                    manualAmount = settings.Amount.Value;
                }
                else
                {
                    var originalPayment = await paymentService.GetPaymentAsync(paymentId, cancellationToken);
                    if (originalPayment is null)
                    {
                        return FailValidation($"Payment {paymentId} was not found.");
                    }

                    var alreadyRefunded = originalPayment.Refunds?
                        .Where(r => r.PaymentSuccess)
                        .Sum(r => Math.Abs(r.Amount)) ?? 0m;
                    manualAmount = Math.Abs(originalPayment.Amount) - alreadyRefunded;
                    if (manualAmount <= 0m)
                    {
                        return FailValidation($"Payment {paymentId} has already been fully refunded.");
                    }
                }

                result = await paymentService.RecordManualRefundAsync(
                    new RecordManualRefundParameters
                    {
                        PaymentId = paymentId,
                        Amount = manualAmount,
                        Reason = reason,
                        IdempotencyKey = idempotencyKey,
                        AuthorizingUser = serviceAccount
                    },
                    cancellationToken);
            }
            else
            {
                result = await paymentService.ProcessRefundAsync(
                    new ProcessRefundParameters
                    {
                        PaymentId = paymentId,
                        Amount = settings.Amount,
                        Reason = reason,
                        IdempotencyKey = idempotencyKey,
                        AuthorizingUser = serviceAccount
                    },
                    cancellationToken);
            }

            if (!result.Success || result.ResultObject is null)
            {
                var errorMessage = result.Messages
                    .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message;
                if (!string.IsNullOrWhiteSpace(errorMessage) &&
                    (errorMessage.Contains("refund limit", StringComparison.OrdinalIgnoreCase) ||
                     errorMessage.Contains("permission to process refunds", StringComparison.OrdinalIgnoreCase) ||
                     errorMessage.Contains("not authorized to issue a refund", StringComparison.OrdinalIgnoreCase) ||
                     errorMessage.Contains("verify your refund limit", StringComparison.OrdinalIgnoreCase)))
                {
                    context.LogError(errorMessage);
                    return ActionResult.Failed(
                        new UnauthorizedAccessException(errorMessage),
                        StepRunErrorCategory.Authentication);
                }

                return FailFromCrudResult(context, result, $"Failed to refund payment {paymentId}.");
            }

            var refund = result.ResultObject;
            var absAmount = Math.Abs(refund.Amount);
            var absStoreAmount = refund.AmountInStoreCurrency.HasValue ? Math.Abs(refund.AmountInStoreCurrency.Value) : (decimal?)null;

            context.LogInfo($"Processed refund {refund.Id} for payment {paymentId} ({absAmount} {refund.CurrencyCode}).");
            return Success(new ProcessRefundActionOutput
            {
                RefundPaymentId = refund.Id,
                OriginalPaymentId = paymentId,
                InvoiceId = refund.InvoiceId,
                RefundAmount = absAmount,
                CurrencyCode = refund.CurrencyCode ?? string.Empty,
                RefundAmountInStoreCurrency = absStoreAmount,
                StoreCurrencyCode = refund.Invoice?.StoreCurrencyCode,
                Reason = reason,
                TransactionId = refund.TransactionId,
                IsManualRefund = settings.IsManualRefund,
                RefundedAtUtc = refund.DateCreated
            });
        }, cancellationToken, authorizer);
    }
}
