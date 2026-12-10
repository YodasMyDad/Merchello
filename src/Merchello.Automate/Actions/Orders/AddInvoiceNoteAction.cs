using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Orders;

[Action(
    MerchelloAutomateConstants.ActionAliases.AddInvoiceNote,
    "Add Invoice Note",
    Description = "Appends an internal or customer-visible timeline note to a Merchello invoice.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-notepad",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class AddInvoiceNoteAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<AddInvoiceNoteActionSettings, AddInvoiceNoteActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<AddInvoiceNoteActionSettings>();
        if (!TryParseRequiredGuid(settings.InvoiceId, nameof(settings.InvoiceId), out var invoiceId, out var err))
        {
            return err!;
        }

        if (string.IsNullOrWhiteSpace(settings.Text))
        {
            return FailValidation("Note text is required.");
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInInvoiceStoreScopeAsync(scope.ServiceProvider, context, invoiceId, async () =>
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();

            var authorName = FormatActorName(context);
            var result = await invoiceService.AddNoteAsync(
                new AddInvoiceNoteParameters
                {
                    InvoiceId = invoiceId,
                    Text = settings.Text.Trim(),
                    VisibleToCustomer = settings.VisibleToCustomer,
                    AuthorId = GetActorUserId(context),
                    AuthorName = authorName
                },
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to add note to invoice {invoiceId}.");
            }

            context.LogInfo($"Added note to invoice {invoiceId} (visibleToCustomer: {settings.VisibleToCustomer}).");
            return Success(new AddInvoiceNoteActionOutput
            {
                InvoiceId = invoiceId,
                Text = result.ResultObject.Description ?? settings.Text.Trim(),
                VisibleToCustomer = result.ResultObject.VisibleToCustomer,
                AuthorName = result.ResultObject.Author ?? authorName,
                DateCreatedUtc = result.ResultObject.DateCreated
            });
        }, cancellationToken);
    }
}
