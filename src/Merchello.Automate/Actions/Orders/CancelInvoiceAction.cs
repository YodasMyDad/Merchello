using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.CancelInvoice,
    "Cancel Invoice",
    Description = "Cancels a Merchello invoice and all of its unfulfilled orders, releasing reserved stock.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-delete",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class CancelInvoiceAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<CancelInvoiceActionSettings, CancelInvoiceActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<CancelInvoiceActionSettings>();
        if (!TryParseRequiredGuid(settings.InvoiceId, nameof(settings.InvoiceId), out var invoiceId, out var err))
        {
            return err!;
        }

        if (string.IsNullOrWhiteSpace(settings.Reason))
        {
            return FailValidation("A cancellation reason is required.");
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInInvoiceStoreScopeAsync(scope.ServiceProvider, context, invoiceId, async () =>
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();

            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await invoiceService.CancelInvoiceAsync(
                new CancelInvoiceParameters
                {
                    InvoiceId = invoiceId,
                    Reason = settings.Reason.Trim(),
                    AuthorId = GetActorUserId(context),
                    AuthorName = FormatActorName(context)
                },
                cancellationToken);

            if (!result.Success)
            {
                return FailFromCrudResult(context, result, $"Failed to cancel invoice {invoiceId}.");
            }

            context.LogInfo($"Cancelled invoice {invoiceId} ({result.ResultObject} orders cancelled).");
            return Success(new CancelInvoiceActionOutput
            {
                InvoiceId = invoiceId,
                CancelledOrderCount = result.ResultObject,
                Reason = settings.Reason.Trim()
            });
        }, cancellationToken);
    }
}
