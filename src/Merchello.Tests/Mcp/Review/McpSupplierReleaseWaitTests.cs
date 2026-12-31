using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// Two proposals for the same order: the one that was approved first waits until the other one is finished.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpSupplierReleaseWaitTests(MerchelloHttpFixture site)
{
    private const McpActionKind Kind = McpActionKind.ReleaseSupplierFulfilment;
    private readonly McpProposalReviewHost _host = new(site);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoRunningProposals_OnlyTheFirstApprovedSends(bool isOtherApprovedLater)
    {
        var (orderId, one, other) = await PrepareAsync(DateTime.UtcNow.AddSeconds(isOtherApprovedLater ? 60 : -60));

        var release = Task.Run(() => new McpProposalReviewHost(site).ApplyAsync(one));
        await Task.Delay(1500);
        await FinishAsync(other);
        var result = await release;

        result.Succeeded.ShouldBe(isOtherApprovedLater, result.ErrorMessage);
        (result.ErrorMessage ?? "").ShouldNotContain("not certain");
        (await CountEmailsAsync(orderId)).ShouldBe(isOtherApprovedLater ? 1 : 0);
    }

    /// <summary>Nothing was sent yet, so the person can approve the same proposal again, and nothing is "not certain".</summary>
    [Fact]
    public async Task RequestCancelledWhileWaiting_LeavesTheProposalOpen()
    {
        var (orderId, one, other) = await PrepareAsync(DateTime.UtcNow.AddSeconds(60));
        using var request = new CancellationTokenSource();

        var release = Task.Run(() => new McpProposalReviewHost(site).ApplyAsync(one, request.Token));
        await WaitUntilRunningAsync(one);
        await request.CancelAsync();
        var cancelled = await release;

        cancelled.Succeeded.ShouldBeFalse();
        cancelled.ErrorMessage!.ShouldContain("Nothing was sent to the supplier.");
        var returned = await _host.QueryAsync(db => db.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == one.Id));
        returned.Status.ShouldBe(McpProposalStatus.Pending);
        returned.ErrorCode.ShouldBeNull();
        returned.ConfirmedAtUtc.ShouldBeNull();
        returned.ConfirmedByUserKey.ShouldBeNull();
        (await CountEmailsAsync(orderId)).ShouldBe(0);

        await FinishAsync(other);
        var again = await _host.ApplyAsync(one);

        again.Succeeded.ShouldBeTrue(again.ErrorMessage);
        (await CountEmailsAsync(orderId)).ShouldBe(1);
    }

    private async Task<(Guid OrderId, McpProposalDetailDto One, McpProposalDetailDto Other)> PrepareAsync(DateTime otherApprovedAt)
    {
        var arguments = await McpProposalScenarios.All.Single(s => s.Name == "supplier fulfilment").PrepareAsync(_host);
        var one = await _host.StageAsync(Kind, arguments);
        var other = await _host.StageAsync(Kind, arguments);
        await _host.QueryAsync(db => db.McpActionProposals.Where(p => p.Id == other.Id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Status, McpProposalStatus.Executing)
            .SetProperty(p => p.ConfirmedAtUtc, otherApprovedAt)));
        return ((Guid)arguments.GetType().GetProperty("orderId")!.GetValue(arguments)!, one, other);
    }

    private async Task WaitUntilRunningAsync(McpProposalDetailDto proposal)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await _host.QueryAsync(db => db.McpActionProposals.AnyAsync(p => p.Id == proposal.Id && p.Status == McpProposalStatus.Executing)))
            {
                await Task.Delay(500);
                return;
            }

            await Task.Delay(100);
        }
    }

    private Task<int> FinishAsync(McpProposalDetailDto proposal) =>
        _host.QueryAsync(db => db.McpActionProposals.Where(p => p.Id == proposal.Id).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Status, McpProposalStatus.Failed)
            .SetProperty(p => p.ErrorCode, "execution_failed")));

    private Task<int> CountEmailsAsync(Guid orderId) =>
        _host.QueryAsync(db => db.OutboundDeliveries.CountAsync(d => d.EntityId == orderId && d.Topic == "fulfilment.supplier_order"));
}
