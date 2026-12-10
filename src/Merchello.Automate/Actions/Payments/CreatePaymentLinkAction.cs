using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Payments.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Payments;

[Action(
    MerchelloAutomateConstants.ActionAliases.CreatePaymentLink,
    "Create Payment Link",
    Description = "Generates a shareable payment URL for an unpaid invoice (ideal for overdue B2B invoice reminders).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-link",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Write)]
public sealed class CreatePaymentLinkAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<CreatePaymentLinkActionSettings, CreatePaymentLinkActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<CreatePaymentLinkActionSettings>();
        if (!TryParseRequiredGuid(settings.InvoiceId, nameof(settings.InvoiceId), out var invoiceId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInInvoiceStoreScopeAsync(scope.ServiceProvider, context, invoiceId, async () =>
        {
            var paymentLinkService = scope.ServiceProvider.GetRequiredService<IPaymentLinkService>();

            var providerAlias = settings.ProviderAlias?.Trim();
            if (string.IsNullOrWhiteSpace(providerAlias))
            {
                var providers = await paymentLinkService.GetPaymentLinkProvidersAsync(cancellationToken);
                providerAlias = providers.FirstOrDefault()?.Alias;
                if (string.IsNullOrWhiteSpace(providerAlias))
                {
                    return FailValidation(
                        "No payment provider supporting payment links is currently enabled, and no ProviderAlias was specified.");
                }
            }

            var result = await paymentLinkService.CreatePaymentLinkAsync(
                invoiceId,
                providerAlias,
                FormatActorName(context),
                cancellationToken);

            if (!result.Success || result.ResultObject is null || string.IsNullOrWhiteSpace(result.ResultObject.PaymentUrl))
            {
                return FailFromCrudResult(context, result, $"Failed to create payment link for invoice {invoiceId}.");
            }

            var link = result.ResultObject;
            context.LogInfo($"Created payment link for invoice {invoiceId} via provider '{link.ProviderAlias ?? providerAlias}'.");
            return Success(new CreatePaymentLinkActionOutput
            {
                InvoiceId = invoiceId,
                PaymentUrl = link.PaymentUrl,
                ProviderLinkId = link.ProviderLinkId,
                ProviderAlias = link.ProviderAlias ?? providerAlias,
                ProviderDisplayName = link.ProviderDisplayName,
                Amount = link.Amount,
                CurrencyCode = link.CurrencyCode,
                CreatedAtUtc = link.CreatedAt
            });
        }, cancellationToken);
    }
}
