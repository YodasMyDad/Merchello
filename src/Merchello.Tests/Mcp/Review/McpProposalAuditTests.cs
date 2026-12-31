using System.Text.Json;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// The audit entry of a proposal exists before anything is applied, so a crash halfway leaves a trace.
/// </summary>
[Collection("Integration Tests")]
public class McpProposalAuditTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public McpProposalAuditTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData(McpActionKind.ProviderHandoff, "mcp.proposal.handoff_started", "mcp.proposal.handoff_completed")]
    [InlineData(McpActionKind.Discount, "mcp.proposal.execution_started", "mcp.proposal.executed")]
    public async Task TheStartedEntry_IsSavedBeforeTheWork_AndTheCompletedEntryAfterIt(McpActionKind kind, string started, string completed)
    {
        List<string?> duringWork = [];
        McpProposalStatus? statusDuringWork = null;
        var handler = new RecordingProposalHandler(kind, async proposal =>
        {
            duringWork = await AuditedAsync(proposal.Id);
            statusDuringWork = await _fixture.DbContext.McpActionProposals.AsNoTracking()
                .Where(p => p.Id == proposal.Id).Select(p => p.Status).SingleAsync();
        });
        var engine = new McpProposalTestEngine(_fixture, [handler]);
        var id = await StageAsync(engine, kind);

        (await ApplyAsync(engine, kind, id)).Succeeded.ShouldBeTrue();

        // This is what remains in the database when the process stops at this point
        duringWork.ShouldContain(started);
        duringWork.ShouldNotContain(completed);
        statusDuringWork.ShouldBe(McpProposalStatus.Executing);
        (await AuditedAsync(id)).ShouldContain(completed);
    }

    [Theory]
    [InlineData(McpActionKind.ProviderHandoff, "mcp.proposal.handoff_failed")]
    [InlineData(McpActionKind.Discount, "mcp.proposal.failed")]
    public async Task WorkThatFails_IsAuditedAsStartedAndFailed(McpActionKind kind, string failed)
    {
        var handler = new RecordingProposalHandler(kind, _ => throw new InvalidOperationException("The gateway does not answer."));
        var engine = new McpProposalTestEngine(_fixture, [handler]);
        var id = await StageAsync(engine, kind);

        (await ApplyAsync(engine, kind, id)).Succeeded.ShouldBeFalse();

        var audited = await AuditedAsync(id);
        audited.ShouldContain(a => a!.EndsWith("_started"));
        audited.ShouldContain(failed);
    }

    [Theory]
    [InlineData(McpActionKind.ProviderHandoff)]
    [InlineData(McpActionKind.Discount)]
    public async Task WhenTheStartedEntryCannotBeSaved_NothingIsApplied(McpActionKind kind)
    {
        var worked = false;
        var handler = new RecordingProposalHandler(kind, _ =>
        {
            worked = true;
            return Task.CompletedTask;
        });
        var audit = new Mock<IMcpAuditService>();
        audit.Setup(a => a.TryRecordAsync(It.IsAny<RecordMcpAuditParameters>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var engine = new McpProposalTestEngine(_fixture, [handler], audit.Object);
        var id = await StageAsync(engine, kind);

        var result = await ApplyAsync(engine, kind, id);

        result.ErrorCode.ShouldBe("audit_unavailable");
        worked.ShouldBeFalse();
        (await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == id)).Status.ShouldBe(McpProposalStatus.Failed);
    }

    [Fact]
    public async Task AHandoffFromTheReleasedVersion_IsRefusedBeforeAnyCredentialIsSaved()
    {
        var worked = false;
        var engine = new McpProposalTestEngine(_fixture, [new RecordingProposalHandler(McpActionKind.ProviderHandoff, _ =>
        {
            worked = true;
            return Task.CompletedTask;
        })]);
        var id = await StageAsync(engine, McpActionKind.ProviderHandoff);
        await _fixture.DbContext.McpActionProposals.Where(p => p.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PreviewJson, """{"affectedCount":1,"changes":[]}"""));

        var result = await ApplyAsync(engine, McpActionKind.ProviderHandoff, id);

        result.StatusCode.ShouldBe(409);
        result.ErrorCode.ShouldBe("proposal_outdated");
        worked.ShouldBeFalse();
    }

    private static async Task<Guid> StageAsync(McpProposalTestEngine engine, McpActionKind kind)
    {
        var staged = await engine.Service.StageAsync(kind, engine.StageContext, JsonSerializer.SerializeToElement(new { name = "New" }));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));
        return staged.ResultObject!.Id;
    }

    private static Task<McpProposalExecutionResult> ApplyAsync(McpProposalTestEngine engine, McpActionKind kind, Guid id) =>
        kind == McpActionKind.ProviderHandoff
            ? engine.Service.CompleteProviderHandoffAsync(id, new CompleteProviderHandoffDto(), engine.User, McpProposalTestEngine.BaseUrl)
            : engine.Service.ExecuteAsync(id, null, engine.User, McpProposalTestEngine.BaseUrl);

    private Task<List<string?>> AuditedAsync(Guid proposalId) =>
        _fixture.DbContext.Set<AuditTrailEntry>().AsNoTracking()
            .Where(a => a.EntityId == proposalId)
            .Select(a => a.ActionDescription)
            .ToListAsync();
}
