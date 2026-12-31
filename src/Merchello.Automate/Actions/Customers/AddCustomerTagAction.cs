using Merchello.Automate.Actions.Base;
using Merchello.Automate.Bridge;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Customers;

[Action(
    MerchelloAutomateConstants.ActionAliases.AddCustomerTag,
    "Add / Remove Customer Tag",
    Description = "Idempotently adds or removes a tag on a Merchello customer (skips save when unchanged).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-tags",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Write)]
public sealed class AddCustomerTagAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<AddCustomerTagActionSettings, AddCustomerTagActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<AddCustomerTagActionSettings>();
        if (!TryParseRequiredGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var err))
        {
            return err!;
        }

        var tag = settings.Tag?.Trim();
        if (string.IsNullOrWhiteSpace(tag))
        {
            return FailValidation("Tag is required.");
        }

        if (!TryParseChoice(settings.Mode, nameof(settings.Mode), "Add", "Remove", out var isRemove, out var isRemoveErr))
        {
            return isRemoveErr!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            var customerService = scope.ServiceProvider.GetRequiredService<ICustomerService>();

            var customer = await customerService.GetByIdAsync(customerId, cancellationToken);
            if (customer is null || customer.IsAnonymized)
            {
                return FailValidation($"Customer {customerId} was not found or has been GDPR anonymized.");
            }

            var existingTags = await customerService.GetCustomerTagsAsync(customerId, cancellationToken);

            var updatedTags = new List<string>(existingTags);
            bool changed;
            if (isRemove)
            {
                changed = updatedTags.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)) > 0;
            }
            else if (updatedTags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
            {
                changed = false;
            }
            else
            {
                updatedTags.Add(tag);
                changed = true;
            }

            if (changed)
            {
                using var suppression = settings.SuppressReTrigger ? MerchelloAutomateRecursionContext.Suppress() : null;
                await customerService.SetCustomerTagsAsync(customerId, updatedTags, cancellationToken);
                context.LogInfo($"{(isRemove ? "Removed" : "Added")} tag '{tag}' on customer {customerId}.");
            }
            else
            {
                context.LogInfo($"Tag '{tag}' already {(isRemove ? "absent from" : "present on")} customer {customerId}; skipped save.");
            }

            return Success(new AddCustomerTagActionOutput
            {
                CustomerId = customerId,
                Tag = tag,
                Mode = isRemove ? "Remove" : "Add",
                Changed = changed,
                Tags = updatedTags
            });
        }, cancellationToken, context);
    }
}
