using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// When a proposal stops halfway, the person and the audit entry get every error and what was and was not saved, and a new
/// proposal that would create the same records gets a warning.
/// </summary>
[Collection("Integration Tests")]
public class McpProposalFailureTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public McpProposalFailureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData(McpActionKind.Discount, "execution_partly_saved")]
    [InlineData(McpActionKind.ProviderHandoff, "handoff_partly_saved")]
    public async Task EveryError_AndWhatWasSaved_ReachThePersonTheProposalAndTheAudit(McpActionKind kind, string code)
    {
        var (engine, id) = await StageAsync(kind, "Shop", Steps(savedSteps: 1, last: Rejected("First error.", "Second error.")));

        var result = await ApplyAsync(engine, kind, id);

        result.ErrorCode.ShouldBe(code);
        string[] expected =
        [
            "First error.", "Second error.", "These changes were saved: step 1.", "These changes were not saved: step 2; step 3.",
            "Check the records before you ask for a new proposal"
        ];
        var proposal = await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == id);
        proposal.ErrorCode.ShouldBe(code);
        var texts = new[] { result.ErrorMessage!, JsonDocument.Parse(proposal.ResultJson!).RootElement.GetProperty("error").GetString()!, await AuditedErrorAsync(id) };
        foreach (var text in texts)
        {
            expected.ShouldAllBe(e => text.Contains(e), text);
        }
    }

    [Fact]
    public async Task AFailureInTheFirstStep_SavedNothing()
    {
        var (engine, id) = await StageAsync(McpActionKind.Discount, "Shop", Steps(savedSteps: 0, last: Rejected("Refused.")));

        var result = await ApplyAsync(engine, McpActionKind.Discount, id);

        result.ErrorCode.ShouldBe("execution_failed");
        result.ErrorMessage.ShouldBe("Refused.\nNothing was saved.");
    }

    [Fact]
    public async Task AnException_LeavesTheCurrentStepUncertain_AndIsOnlyShownInTheRecord()
    {
        var (engine, id) = await StageAsync(
            McpActionKind.Discount,
            "Shop",
            Steps(savedSteps: 1, last: () => throw new InvalidOperationException("Connection to db-01 lost")));

        var result = await ApplyAsync(engine, McpActionKind.Discount, id);

        result.ErrorMessage!.ShouldContain("These changes were saved: step 1.");
        result.ErrorMessage!.ShouldContain("It is not certain whether this change was saved: step 2.");
        result.ErrorMessage!.ShouldContain("These changes were not saved: step 3.");
        result.ErrorMessage!.ShouldNotContain("db-01");
        (await AuditedErrorAsync(id)).ShouldContain("Connection to db-01 lost");
    }

    [Theory]
    [InlineData(1, "Shop", true)]
    [InlineData(1, "Another shop", false)]
    [InlineData(0, "Shop", false)]
    public async Task ANewProposalForTheSameRecords_GetsAWarning_WhenTheFirstWasPartlySaved(int savedSteps, string secondName, bool warned)
    {
        var (engine, id) = await StageAsync(McpActionKind.Discount, "Shop", Steps(savedSteps, last: Rejected("Refused.")));
        (await ApplyAsync(engine, McpActionKind.Discount, id)).Succeeded.ShouldBeFalse();

        var warnings = await StageAgainAsync(engine, secondName);

        warnings.Any(w => w.Contains("stopped halfway and may already have created: 'Record ’Shop’'")).ShouldBe(warned);
    }

    [Fact]
    public async Task AProposalThatWasRunningWhenTheSiteStopped_IsExplained_AndGivesTheWarning()
    {
        var (engine, id) = await StageAsync(McpActionKind.Discount, "Shop", Steps(savedSteps: 1, last: Rejected("Refused.")));
        await _fixture.DbContext.McpActionProposals.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Status, McpProposalStatus.Executing)
            .SetProperty(p => p.DateUpdatedUtc, DateTime.UtcNow.AddHours(-2)));

        await new McpMaintenanceService(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>()).RunCleanupAsync();

        var proposal = await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == id);
        proposal.Status.ShouldBe(McpProposalStatus.Failed);
        proposal.ErrorCode.ShouldBe("execution_abandoned");
        JsonDocument.Parse(proposal.ResultJson!).RootElement.GetProperty("error").GetString()!.ShouldContain("It is not known which of its changes were saved.");
        (await StageAgainAsync(engine, "Shop")).ShouldContain(w => w.Contains("stopped halfway"));
    }

    [Theory]
    [InlineData(McpProposalStatus.Executed, 100, true, "")]
    [InlineData(McpProposalStatus.Executed, 100, false, "")] // An earlier version cleared the rest
    [InlineData(McpProposalStatus.Executed, 80, true, "For Jane Doe")]
    [InlineData(McpProposalStatus.Pending, 100, true, "For Jane Doe")]
    public async Task AfterNinetyDays_TheSummaryIsClearedLikeThePayload(McpProposalStatus status, int ageInDays, bool hasPayload, string summary)
    {
        var (_, id) = await StageAsync(McpActionKind.Discount, "Shop", Steps(savedSteps: 0, last: Rejected("Refused.")));
        var created = DateTime.UtcNow.AddDays(-ageInDays);
        await _fixture.DbContext.McpActionProposals.Where(p => p.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Summary, "For Jane Doe")
            .SetProperty(p => p.PayloadJson, hasPayload ? "{}" : null)
            .SetProperty(p => p.PreviewJson, hasPayload ? "{}" : null)
            .SetProperty(p => p.Status, status)
            .SetProperty(p => p.ExpiresAtUtc, DateTime.UtcNow.AddDays(1))
            .SetProperty(p => p.DateCreatedUtc, created)
            .SetProperty(p => p.DateUpdatedUtc, hasPayload ? created : DateTime.UtcNow.AddDays(-1)));

        await new McpMaintenanceService(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>()).RunCleanupAsync();

        var proposal = await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == id);
        proposal.Summary.ShouldBe(summary);
        (proposal.PayloadJson == null).ShouldBe(summary.Length == 0);
    }

    private async Task<(McpProposalTestEngine Engine, Guid Id)> StageAsync(
        McpActionKind kind,
        string name,
        Func<McpProposalExecuteContext, Task<CrudResult<object>?>> work)
    {
        var engine = new McpProposalTestEngine(_fixture, [new RecordingProposalHandler(kind, (_, context) => work(context), isNew: true)]);
        var staged = await engine.Service.StageAsync(kind, engine.StageContext, JsonSerializer.SerializeToElement(new { name }));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        return (engine, staged.ResultObject!.Id);
    }

    private static async Task<List<string>> StageAgainAsync(McpProposalTestEngine engine, string name)
    {
        var staged = await engine.Service.StageAsync(McpActionKind.Discount, engine.StageContext, JsonSerializer.SerializeToElement(new { name }));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        return staged.ResultObject!.Preview!.Warnings.ToList();
    }

    private static Task<McpProposalExecutionResult> ApplyAsync(McpProposalTestEngine engine, McpActionKind kind, Guid id) =>
        kind == McpActionKind.ProviderHandoff
            ? engine.Service.CompleteProviderHandoffAsync(id, new CompleteProviderHandoffDto(), engine.User, McpProposalTestEngine.BaseUrl)
            : engine.Service.ExecuteAsync(id, null, engine.User, McpProposalTestEngine.BaseUrl);

    /// <summary>Three steps. The one after <paramref name="savedSteps"/> ends with <paramref name="last"/>.</summary>
    private static Func<McpProposalExecuteContext, Task<CrudResult<object>?>> Steps(int savedSteps, Func<CrudResult<object>> last) => context =>
    {
        for (var i = 0; i < 3; i++)
        {
            var step = i;
            context.Progress.AddStep($"step {i + 1}", "Failed.", () => Task.FromResult(step == savedSteps ? last() : new CrudResult<object> { ResultObject = new object() }));
        }

        return context.Progress.RunStepsAsync();
    };

    private static Func<CrudResult<object>> Rejected(params string[] errors) => () =>
    {
        var result = new CrudResult<object>();
        foreach (var error in errors)
        {
            result.AddErrorMessage(error);
        }

        return result;
    };

    private async Task<string> AuditedErrorAsync(Guid proposalId)
    {
        var entries = await _fixture.DbContext.Set<AuditTrailEntry>().AsNoTracking().Where(a => a.EntityId == proposalId).ToListAsync();
        return entries.Select(a => a.ExtendedData.GetValueOrDefault("error")?.UnwrapJsonElement()?.ToString()).Single(e => e != null)!;
    }
}
