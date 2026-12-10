using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Customers;

[Action(
    MerchelloAutomateConstants.ActionAliases.UpdateCustomerFlags,
    "Update Customer Flags",
    Description = "Updates risk flag, marketing consent, tax-exempt status, or appends internal notes on a Merchello customer.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-flag-alt",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Write)]
public sealed class UpdateCustomerFlagsAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<UpdateCustomerFlagsActionSettings, UpdateCustomerFlagsActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<UpdateCustomerFlagsActionSettings>();
        if (!TryParseRequiredGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var err))
        {
            return err!;
        }

        if (!TryParseTriStateBool(settings.IsFlagged, out var isFlagged))
        {
            return FailValidation("IsFlagged must be empty, true, or false.");
        }

        if (!TryParseTriStateBool(settings.AcceptsMarketing, out var acceptsMarketing))
        {
            return FailValidation("AcceptsMarketing must be empty, true, or false.");
        }

        if (!TryParseTriStateBool(settings.TaxExempt, out var taxExempt))
        {
            return FailValidation("TaxExempt must be empty, true, or false.");
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, storeIdOrKey: null, async () =>
        {
            var customerService = scope.ServiceProvider.GetRequiredService<ICustomerService>();

            var existing = await customerService.GetByIdAsync(customerId, cancellationToken);
            if (existing is null || existing.IsAnonymized)
            {
                return FailValidation($"Customer {customerId} was not found or has been GDPR anonymized.");
            }

            var noteToAppend = settings.AppendNote?.Trim();
            var flagChanged = isFlagged.HasValue && isFlagged.Value != existing.IsFlagged;
            var marketingChanged = acceptsMarketing.HasValue && acceptsMarketing.Value != existing.AcceptsMarketing;
            var taxChanged = taxExempt.HasValue && taxExempt.Value != existing.TaxExempt;
            var hasNote = !string.IsNullOrWhiteSpace(noteToAppend);

            if (!flagChanged && !marketingChanged && !taxChanged && !hasNote)
            {
                context.LogInfo($"Customer {customerId} already matches requested flags; skipped update.");
                return Success(new UpdateCustomerFlagsActionOutput
                {
                    CustomerId = customerId,
                    IsFlagged = existing.IsFlagged,
                    AcceptsMarketing = existing.AcceptsMarketing,
                    TaxExempt = existing.TaxExempt,
                    Changed = false
                });
            }

            string? combinedNotes = null;
            if (hasNote)
            {
                var stamp = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC - {FormatActorName(context)}] {noteToAppend}";
                combinedNotes = string.IsNullOrWhiteSpace(existing.Notes)
                    ? stamp
                    : $"{existing.Notes}{Environment.NewLine}{stamp}";
            }

            using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
            var result = await customerService.UpdateAsync(
                new UpdateCustomerParameters
                {
                    Id = customerId,
                    IsFlagged = isFlagged,
                    AcceptsMarketing = acceptsMarketing,
                    TaxExempt = taxExempt,
                    Notes = combinedNotes
                },
                cancellationToken);

            if (!result.Success || result.ResultObject is null)
            {
                return FailFromCrudResult(context, result, $"Failed to update customer {customerId}.");
            }

            var updated = result.ResultObject;
            context.LogInfo($"Updated customer {customerId} (flagged={updated.IsFlagged}, marketing={updated.AcceptsMarketing}, taxExempt={updated.TaxExempt}).");
            return Success(new UpdateCustomerFlagsActionOutput
            {
                CustomerId = updated.Id,
                IsFlagged = updated.IsFlagged,
                AcceptsMarketing = updated.AcceptsMarketing,
                TaxExempt = updated.TaxExempt,
                Changed = true
            });
        }, cancellationToken, context);
    }
}
