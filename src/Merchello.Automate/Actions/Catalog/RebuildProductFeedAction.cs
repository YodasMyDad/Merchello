using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Authorization;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.StepTypes;

namespace Merchello.Automate.Actions.Catalog;

[Action(
    MerchelloAutomateConstants.ActionAliases.RebuildProductFeed,
    "Rebuild Product Feed",
    Description = "Rebuilds a Google Shopping, Meta, or OpenAI product feed XML snapshot and branches on Rebuilt or Failed.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-rss",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Write)]
public sealed class RebuildProductFeedAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<RebuildProductFeedActionSettings, RebuildProductFeedActionOutput>(infrastructure, serviceScopeFactory)
{
    public override IReadOnlyList<StepOutcome> GetOutcomes() =>
    [
        new(MerchelloAutomateConstants.Outcomes.Rebuilt, "Rebuilt") { IsDefault = true },
        new(MerchelloAutomateConstants.Outcomes.Failed, "Failed")
    ];

    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<RebuildProductFeedActionSettings>();
        if (!TryParseRequiredGuid(settings.FeedId, nameof(settings.FeedId), out var feedId, out var err))
        {
            return err!;
        }

        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInProductFeedStoreScopeAsync(scope.ServiceProvider, context, feedId, async () =>
        {
            var feedService = scope.ServiceProvider.GetRequiredService<IProductFeedService>();

            var result = await feedService.RebuildAsync(feedId, cancellationToken);
            if (result is null)
            {
                context.LogWarning($"Product feed {feedId} was not found.");
                return SuccessWithOutcome(
                    MerchelloAutomateConstants.Outcomes.Failed,
                    new RebuildProductFeedActionOutput
                    {
                        FeedId = feedId,
                        Success = false,
                        Error = $"Product feed '{feedId}' was not found."
                    });
            }

            var output = new RebuildProductFeedActionOutput
            {
                FeedId = feedId,
                Success = result.Success,
                ProductItemCount = result.ProductItemCount,
                PromotionCount = result.PromotionCount,
                WarningCount = result.WarningCount,
                Warnings = result.Warnings ?? [],
                GeneratedAtUtc = result.GeneratedAtUtc,
                Error = result.Error
            };

            if (result.Success)
            {
                context.LogInfo(
                    $"Rebuilt product feed {feedId}: {result.ProductItemCount} items, {result.PromotionCount} promotions, {result.WarningCount} warnings.");
                return SuccessWithOutcome(MerchelloAutomateConstants.Outcomes.Rebuilt, output);
            }

            context.LogWarning($"Product feed {feedId} rebuild reported failure: {result.Error}");
            return SuccessWithOutcome(MerchelloAutomateConstants.Outcomes.Failed, output);
        }, cancellationToken);
    }
}
