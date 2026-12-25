using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// A refund that version 2.14.2 sent for a return and never finished. When staff say that it was made, it is linked to the
/// refund that the gateway reported, and to no other.
/// </summary>
[Collection("Integration Tests")]
public class LeftoverReturnRefundTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private FakeRefundGateway _card = null!;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TwoLeftovers_OfTheSameAmount_NeverShareOneReportedRefund(int reported)
    {
        var (s, other) = await TwoAsync();
        await LeaveAsync(s, s.ReturnId);
        await LeaveAsync(s, other);
        var keys = new[] { s.ReturnId, other }.Take(reported);
        foreach (var id in keys)
        {
            await s.ReceiveRefundWebhookAsync(_card.ReferenceOf(ReturnRefundPlans.GetIdempotencyKey(id, 1)), s.Payments[0], 50m);
        }

        var a = await RecordAsync(s, s.ReturnId);
        a.Success.ShouldBeTrue(a.Messages.FirstOrDefault()?.Message);
        var b = await RecordAsync(s, other);
        b.Success.ShouldBeTrue(b.Messages.FirstOrDefault()?.Message);

        var refunds = await s.LoadRefundsAsync();
        refunds.Sum(r => -r.Amount).ShouldBe(100m);
        var returns = await fixture.DbContext.Returns.AsNoTracking().ToListAsync();
        returns.Select(r => r.RefundPaymentId).Distinct().Count().ShouldBe(2);
        _card.Requests.Count.ShouldBe(2);
    }

    /// <summary>The other return was finished by 2.14.2 with a row that the webhook made: no key and no plan, only its RefundPaymentId.</summary>
    [Fact]
    public async Task Leftover_DoesNotTakeTheRefundOfAReturnThatWasFinishedBefore()
    {
        var (s, other) = await TwoAsync();
        await LeaveAsync(s, other);
        await s.ReceiveRefundWebhookAsync(_card.ReferenceOf(ReturnRefundPlans.GetIdempotencyKey(other, 1)), s.Payments[0], 50m);
        var row = (await s.LoadRefundsAsync()).Single();
        await fixture.DbContext.Returns.Where(r => r.Id == other).ExecuteUpdateAsync(x => x
            .SetProperty(r => r.Status, ReturnStatus.Completed).SetProperty(r => r.RefundPaymentId, row.Id));
        await LeaveAsync(s, s.ReturnId);

        (await RecordAsync(s, s.ReturnId)).Success.ShouldBeTrue();

        (await s.LoadRefundsAsync()).Sum(r => -r.Amount).ShouldBe(100m);
        (await s.LoadAsync()).RefundPaymentId.ShouldNotBe(row.Id);
    }

    /// <summary>Staff gave 50 on the order page as goodwill. The leftover is another 50 that the gateway did not report.</summary>
    [Fact]
    public async Task Leftover_DoesNotTakeAGoodwillRefundFromTheOrderPage()
    {
        var (s, _) = await TwoAsync();
        await LeaveAsync(s, s.ReturnId);
        await RefundOnTheOrderPageAsync(s, 50m);
        _card.TotalRefunded.ShouldBe(100m);

        (await RecordAsync(s, s.ReturnId)).Success.ShouldBeTrue();

        (await s.LoadRefundsAsync()).Sum(r => -r.Amount).ShouldBe(100m);
    }

    [Theory]
    [InlineData(40, "another amount")]
    [InlineData(50, "failed")]
    public async Task Leftover_DoesNotTakeAReportedRefundThatDoesNotFit(int amount, string why)
    {
        var (s, _) = await TwoAsync();
        await LeaveAsync(s, s.ReturnId);
        await s.ReceiveRefundWebhookAsync("re_other", s.Payments[0], amount);
        var row = (await s.LoadRefundsAsync()).Single();
        if (why == "failed")
        {
            await fixture.DbContext.Payments.Where(p => p.Id == row.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.PaymentSuccess, false));
        }

        await RecordAsync(s, s.ReturnId);

        (await s.LoadAsync()).RefundPaymentId.ShouldNotBe(row.Id);
    }

    /// <summary>Staff refunded everything on the order page since then, so the return has nothing left to refund.</summary>
    [Fact]
    public async Task Leftover_WhosePaymentWasRefundedCompletelySince_CanBeCancelled()
    {
        var (s, _) = await TwoAsync();
        await LeaveAsync(s, s.ReturnId);
        await RefundOnTheOrderPageAsync(s, 100m);

        var cancelled = await s.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = s.ReturnId, Reason = "Refunded on the order page" });

        cancelled.Success.ShouldBeTrue(cancelled.Messages.FirstOrDefault()?.Message);
        (await s.LoadAsync()).Status.ShouldBe(ReturnStatus.Cancelled);
        (await s.LoadRefundsAsync()).Sum(r => -r.Amount).ShouldBe(100m);
    }

    private async Task<(ReturnScenario, Guid)> TwoAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        _card = FakeRefundGateway.Register(fixture, "card");
        var s = await new ReturnScenario(fixture).ReceiveAsync(100m, [("card", 100m)]);
        var other = await s.AddReturnAsync();
        await fixture.DbContext.Set<ReturnLineItem>().ExecuteUpdateAsync(x => x.SetProperty(l => l.RefundAmount, 50m));
        await fixture.DbContext.Returns.ExecuteUpdateAsync(x => x.SetProperty(r => r.RefundAmount, 50m));
        return (s, other);
    }

    private async Task LeaveAsync(ReturnScenario s, Guid id)
    {
        _card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await s.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = id, OverrideRefundAmount = 50m });
        await s.LeaveBehindByOlderVersionAsync(TimeSpan.FromHours(3), id);
    }

    /// <summary>Does what 2.14.2 did: it refunded on the order page while a return was still in the middle of its refund.</summary>
    private async Task RefundOnTheOrderPageAsync(ReturnScenario s, decimal amount)
    {
        await SetStatusAsync(ReturnStatus.Received);
        var refund = await fixture.GetService<IPaymentService>().ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = s.Payments[0].Id, Amount = amount, Reason = "Goodwill", IdempotencyKey = $"refund-{Guid.NewGuid()}"
        });
        refund.Success.ShouldBeTrue(refund.Messages.FirstOrDefault()?.Message);
        await SetStatusAsync(ReturnStatus.Processing);

        Task SetStatusAsync(ReturnStatus status) =>
            fixture.DbContext.Returns.Where(r => r.Id == s.ReturnId).ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, status));
    }

    private static Task<CrudResult<Return>> RecordAsync(ReturnScenario s, Guid id) =>
        s.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = id, OverrideRefundAmount = 50m, UnconfirmedRefunds = [new UnconfirmedRefundDecision(1, UnconfirmedRefundAction.RecordAsRefunded)]
        });
}
