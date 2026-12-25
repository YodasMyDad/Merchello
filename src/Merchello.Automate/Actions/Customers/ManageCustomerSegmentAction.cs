using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;

namespace Merchello.Automate.Actions.Customers;

[Action(
    MerchelloAutomateConstants.ActionAliases.ManageCustomerSegment,
    "Add / Remove Customer Segment Member",
    Description = "Adds or removes a customer from a manual Merchello customer segment.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-users",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Write)]
public sealed class ManageCustomerSegmentAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<ManageCustomerSegmentActionSettings, ManageCustomerSegmentActionOutput>(infrastructure, serviceScopeFactory)
{
    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<ManageCustomerSegmentActionSettings>();
        if (!TryParseRequiredGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var custErr))
        {
            return custErr!;
        }

        if (!TryParseRequiredGuid(settings.SegmentId, nameof(settings.SegmentId), out var segmentId, out var segErr))
        {
            return segErr!;
        }

        if (!TryParseChoice(settings.Mode, nameof(settings.Mode), "Add", "Remove", out var isRemove, out var isRemoveErr))
        {
            return isRemoveErr!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            var segmentService = scope.ServiceProvider.GetRequiredService<ICustomerSegmentService>();

            var segment = await segmentService.GetByIdAsync(segmentId, cancellationToken);
            if (segment is null)
            {
                return FailValidation($"Customer segment {segmentId} was not found.");
            }

            if (segment.SegmentType != CustomerSegmentType.Manual)
            {
                return FailValidation($"Customer segment '{segment.Name}' is automated; membership can only be modified on manual segments.");
            }

            var result = isRemove
                ? await segmentService.RemoveMembersAsync(segmentId, [customerId], cancellationToken)
                : await segmentService.AddMembersAsync(
                    new AddSegmentMembersParameters
                    {
                        SegmentId = segmentId,
                        CustomerIds = [customerId],
                        AddedBy = GetActorUserId(context),
                        Notes = string.IsNullOrWhiteSpace(settings.Notes) ? FormatActorName(context) : settings.Notes.Trim()
                    },
                    cancellationToken);

            if (!result.Success)
            {
                return FailFromCrudResult(context, result, $"Failed to update segment '{segment.Name}' for customer {customerId}.");
            }

            context.LogInfo($"{(isRemove ? "Removed" : "Added")} customer {customerId} {(isRemove ? "from" : "to")} manual segment '{segment.Name}'.");
            return Success(new ManageCustomerSegmentActionOutput
            {
                CustomerId = customerId,
                SegmentId = segmentId,
                SegmentName = segment.Name,
                Mode = isRemove ? "Remove" : "Add"
            });
        }, cancellationToken, context);
    }
}
