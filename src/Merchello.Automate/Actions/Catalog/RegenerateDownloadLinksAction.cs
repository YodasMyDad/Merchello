using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Catalog;

[Action(
    MerchelloAutomateConstants.ActionAliases.RegenerateDownloadLinks,
    "Regenerate Download Links",
    Description = "Invalidates old digital download links for an invoice and issues fresh links (returns safe metadata without raw secret tokens).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-download-alt",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class RegenerateDownloadLinksAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<RegenerateDownloadLinksActionSettings, RegenerateDownloadLinksActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<RegenerateDownloadLinksActionSettings>();
        if (!TryParseRequiredGuid(settings.InvoiceId, nameof(settings.InvoiceId), out var invoiceId, out var err))
        {
            return err!;
        }

        if (!TryParseOptionalInt(settings.NewExpiryDays, nameof(settings.NewExpiryDays), out var newExpiryDays, out var expiryErr))
        {
            return expiryErr!;
        }

        if (newExpiryDays <= 0)
        {
            return FailValidation("NewExpiryDays must be greater than zero when provided.");
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInInvoiceStoreScopeAsync(scope.ServiceProvider, context, invoiceId, async () =>
        {
            var digitalProductService = scope.ServiceProvider.GetRequiredService<IDigitalProductService>();

            var result = await digitalProductService.RegenerateDownloadLinksAsync(
                new RegenerateDownloadLinksParameters
                {
                    InvoiceId = invoiceId,
                    NewExpiryDays = newExpiryDays
                },
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to regenerate download links for invoice {invoiceId}.");
            }

            LogWarnings(context, result);
            var links = result.ResultObject;
            var earliestExpiry = links
                .Where(l => l.ExpiresUtc.HasValue)
                .Select(l => l.ExpiresUtc!.Value)
                .OrderBy(d => d)
                .Cast<DateTime?>()
                .FirstOrDefault();

            context.LogInfo($"Regenerated {links.Count} digital download link(s) for invoice {invoiceId}.");
            return Success(new RegenerateDownloadLinksActionOutput
            {
                InvoiceId = invoiceId,
                LinkCount = links.Count,
                FileNames = links.Select(l => l.FileName).Where(f => !string.IsNullOrWhiteSpace(f)).ToList(),
                EarliestExpiryUtc = earliestExpiry
            });
        }, cancellationToken);
    }
}
