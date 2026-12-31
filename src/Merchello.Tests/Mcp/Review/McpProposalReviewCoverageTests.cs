using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Tests.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// Applies a proposal of every kind in a real site and compares the database before and after with the list that the
/// reviewer saw. A handler that is added later needs a scenario here, and fails when it changes something it does not list.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpProposalReviewCoverageTests(MerchelloHttpFixture site)
{
    // Written about a change, not changed by it
    internal static readonly HashSet<string> LogTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "merchelloMcpActionProposals", "merchelloAuditTrailEntries", "merchelloInventoryMovements", "merchelloOutboundDeliveries"
    };

    // Set by the services themselves on every write
    internal static readonly HashSet<string> TechnicalColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "DateCreated", "DateUpdated", "DateCreatedUtc", "DateUpdatedUtc", "DateModified", "CreateDate", "UpdateDate", "ConcurrencyToken", "ConcurrencyStamp", "RowVersion",
        "CreatedBy", "PerformedBy", "Author", "AuthorId", "Id", "TotalSent", "TotalFailed", "LastSentUtc"
    };

    private readonly McpProposalReviewHost _host = new(site);

    public static TheoryData<string> ScenarioNames => new(McpProposalScenarios.All.Select(s => s.Name));

    [Fact]
    public async Task EveryActionKind_HasAHandlerThatListsItsChanges_AndAScenarioHere()
    {
        await using var scope = site.Services.CreateAsyncScope();
        var handlers = scope.ServiceProvider.GetServices<IMcpProposalHandler>().ToList();

        handlers.Select(h => h.ActionKind).ShouldBe(Enum.GetValues<McpActionKind>(), ignoreOrder: true);
        McpProposalScenarios.All.Select(s => s.Kind).Distinct().ShouldBe(Enum.GetValues<McpActionKind>(), ignoreOrder: true);
        foreach (var handler in handlers)
        {
            handler.GetType().GetMethod(nameof(IMcpProposalHandler.ReadCurrentStateAsync))
                .ShouldNotBeNull($"{handler.GetType().Name} does not read the current values, so its proposals are refused.");
        }
    }

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public async Task ApplyingAProposal_ChangesOnlyWhatTheReviewerSaw(string scenarioName)
    {
        var scenario = McpProposalScenarios.All.Single(s => s.Name == scenarioName);
        var secondStoreId = await _host.SecondStoreAsync();
        var arguments = await scenario.PrepareAsync(_host);
        _host.StoreId = scenario.InSecondStore ? secondStoreId : null;
        var proposal = await _host.StageAsync(scenario.Kind, arguments);
        var payload = await _host.PayloadOfAsync(proposal.Id);
        var before = await DatabaseSnapshot.TakeAsync(site.Services, LogTables);

        var result = await _host.ApplyAsync(proposal, scenario.Secrets);

        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
        var after = await DatabaseSnapshot.TakeAsync(site.Services, LogTables);
        var changes = before.CompareTo(after, (_, column) => TechnicalColumns.Contains(column));
        var knownValues = before.NewKeys(after);
        knownValues.UnionWith(scenario.Secrets?.Values.AsEnumerable() ?? []);
        changes.ShouldNotBeEmpty();
        new ShownChanges(proposal.Preview!.Changes, knownValues, ChangedRecords(proposal), TechnicalColumns, proposal.StoreId)
            .FindDifferences(changes)
            .ShouldBeEmpty($"The list: {string.Join(" | ", proposal.Preview.Changes.Select(c => $"{c.Entity}/{c.Field}: {c.OldValue} -> {c.NewValue}"))}");

        if (scenario.ReachesListedValues)
        {
            // Everything that was listed is really there: the same payload has nothing left to change.
            (await _host.ListChangesAsync(scenario.Kind, payload)).Select(c => $"{c.Entity}/{c.Field}: {c.OldValue} -> {c.NewValue}").ShouldBeEmpty();
        }
    }

    internal static HashSet<string> ChangedRecords(McpProposalDetailDto proposal) =>
        proposal.TargetIds.Select(id => id.Split(':')[^1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
