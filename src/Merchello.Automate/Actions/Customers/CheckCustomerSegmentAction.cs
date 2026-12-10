using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.StepTypes;

namespace Merchello.Automate.Actions.Customers;

[Action(
    MerchelloAutomateConstants.ActionAliases.CheckCustomerSegment,
    "Check Customer Segment",
    Description = "Evaluates whether a customer belongs to a manual or automated Merchello segment and branches accordingly.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-users",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Read)]
public sealed class CheckCustomerSegmentAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<CheckCustomerSegmentActionSettings, CheckCustomerSegmentActionOutput>(infrastructure, serviceScopeFactory)
{
    public override IReadOnlyList<StepOutcome> GetOutcomes() =>
    [
        new(MerchelloAutomateConstants.Outcomes.InSegment, "In Segment") { IsDefault = true },
        new(MerchelloAutomateConstants.Outcomes.NotInSegment, "Not In Segment")
    ];

    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<CheckCustomerSegmentActionSettings>();
        if (!TryParseRequiredGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var custErr))
        {
            return custErr!;
        }

        if (!TryParseRequiredGuid(settings.SegmentId, nameof(settings.SegmentId), out var segmentId, out var segErr))
        {
            return segErr!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, storeIdOrKey: null, async () =>
        {
            var segmentService = scope.ServiceProvider.GetRequiredService<ICustomerSegmentService>();

            var segment = await segmentService.GetByIdAsync(segmentId, cancellationToken);
            if (segment is null)
            {
                return FailValidation($"Customer segment {segmentId} does not exist.");
            }

            var isMember = await segmentService.IsCustomerInSegmentAsync(segmentId, customerId, cancellationToken);
            var output = new CheckCustomerSegmentActionOutput
            {
                CustomerId = customerId,
                SegmentId = segmentId,
                SegmentName = segment.Name,
                IsMember = isMember
            };

            var outcome = isMember
                ? MerchelloAutomateConstants.Outcomes.InSegment
                : MerchelloAutomateConstants.Outcomes.NotInSegment;

            context.LogInfo($"Customer {customerId} membership in segment '{segment.Name}': {isMember}.");
            return SuccessWithOutcome(outcome, output);
        }, cancellationToken, context);
    }
}
