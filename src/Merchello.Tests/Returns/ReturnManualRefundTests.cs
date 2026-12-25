using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// The part of a refund that no gateway can make: a return is only completed once staff say that they paid it back.
/// </summary>
[Collection("Integration Tests")]
public class ReturnManualRefundTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnManualRefundTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData("purchase-order")]
    [InlineData("removed-gateway")]
    [InlineData("manual")]
    public async Task ProcessRefund_WithAPartNoGatewayCanRefund_StaysOpenUntilStaffConfirmThatPart(string alias)
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), (alias, 30m)]);
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var service = scenario.CreateService(publisher);

        foreach (var _ in Enumerable.Range(0, 2))
        {
            var result = await service.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId });

            result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
            result.Messages.Single(m => m.ResultMessageType == ResultMessageType.Warning).Message!.ShouldContain("£30.00");
            result.ResultObject!.Status.ShouldBe(ReturnStatus.Processing);
        }

        card.Requests.Count.ShouldBe(1);
        var open = await scenario.LoadDetailAsync();
        open.RefundedAmount.ShouldBe(70m);
        open.OpenRefundAmount.ShouldBe(30m);
        open.ManualAmountDue.ShouldBe(30m);
        open.Refunds.Select(r => r.Status).ShouldBe([ReturnRefundPartStatus.Refunded, ReturnRefundPartStatus.AwaitingManualPayment]);

        var confirmed = await service.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, ManualAmountPaid = 30m });

        confirmed.Success.ShouldBeTrue(confirmed.Messages.FirstOrDefault()?.Message);
        confirmed.Messages.ShouldBeEmpty();
        card.TotalRefunded.ShouldBe(70m);
        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBe(ReturnStatus.Completed);
        ret.RefundAmount.ShouldBe(100m);
        (await scenario.LoadRefundsAsync()).Select(r => r.Amount).Order().ShouldBe([-70m, -30m]);
        (await scenario.LoadDetailAsync()).ManualAmountDue.ShouldBe(0m);
        publisher.Published.OfType<ReturnRefundedNotification>().Single().RefundAmount.ShouldBe(100m);
        publisher.Published.OfType<ReturnStatusChangedNotification>().Select(n => n.NewStatus).ShouldBe([ReturnStatus.Processing, ReturnStatus.Completed]);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 30)]
    public async Task ProcessRefund_WhenStaffConfirmAtOnce_CompletesTheReturn(bool isManualRefund, int? manualAmountPaid)
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), ("purchase-order", 30m)]);

        var result = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            IsManualRefund = isManualRefund,
            ManualAmountPaid = manualAmountPaid
        });

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        card.TotalRefunded.ShouldBe(isManualRefund ? 0m : 70m);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
        (await scenario.LoadRefundsAsync()).Sum(r => r.Amount).ShouldBe(-100m);
    }

    [Theory]
    [InlineData("purchase-order", 40)]
    [InlineData("card", 30)]
    public async Task ProcessRefund_WhenStaffConfirmAnotherAmount_RefundsNothing(string alias, int manualAmountPaid)
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), (alias, 30m)]);

        var result = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, ManualAmountPaid = manualAmountPaid });

        result.Success.ShouldBeFalse();
        card.Requests.ShouldBeEmpty();
        (await scenario.LoadRefundsAsync()).ShouldBeEmpty();
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Received);
    }

    [Fact]
    public async Task PreviewRefund_SaysWhichPartStaffMustPay_AndChangesNothing()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), ("purchase-order", 30m)]);

        var preview = await scenario.Returns.PreviewRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId });

        preview.ResultObject!.AutomaticAmount.ShouldBe(70m);
        preview.ResultObject.FormattedManualAmount.ShouldBe("£30.00");
        preview.ResultObject.Parts.Select(p => (p.PaymentMethod, p.Amount, p.IsManual)).ShouldBe([("card", 70m, false), ("purchase-order", 30m, true)]);
        (await scenario.Returns.PreviewRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, OverrideRefundAmount = 101m })).Success.ShouldBeFalse();
        card.Requests.ShouldBeEmpty();
        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBe(ReturnStatus.Received);
        ret.ExtendedData.ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessRefund_WhenTheManualPartWasRecordedOnTheOrderPage_CompletesWithoutRecordingItAgain()
    {
        FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), ("purchase-order", 30m)]);
        await scenario.RefundAsync();
        (await _fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = scenario.Payments[1].Id,
            Amount = 30m,
            Reason = "Paid by bank transfer"
        })).Success.ShouldBeTrue();

        var result = await scenario.RefundAsync();

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
        (await scenario.LoadRefundsAsync()).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("store credit")]
    [InlineData("cancel")]
    public async Task ProcessRefund_ThatOnlyWaitsForStaff_CanStillEndInAnotherWay(string way)
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(30m, [("purchase-order", 30m)]);
        (await scenario.RefundAsync()).ResultObject!.Status.ShouldBe(ReturnStatus.Processing);

        CrudResult<Return> result = way == "cancel"
            ? await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Customer kept it" })
            : await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, ReturnTypeOverride = ReturnType.StoreCredit });

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        (await scenario.LoadAsync()).Status.ShouldBe(way == "cancel" ? ReturnStatus.Cancelled : ReturnStatus.Completed);
        (await scenario.LoadRefundsAsync()).ShouldBeEmpty();
        (await scenario.LoadDetailAsync()).Refunds.ShouldNotContain(r => r.Status == ReturnRefundPartStatus.AwaitingManualPayment);
    }

    [Fact]
    public async Task ProcessRefund_WhenTheGatewayRefusesItsPart_ReceivesTheReturnAgain()
    {
        FakeRefundGateway.Register(_fixture, "gift-card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("gift-card", 70m), ("purchase-order", 30m)]);
        FakeRefundGateway.Register(_fixture, "gift-card").Answers.Enqueue(FakeRefundAnswer.Failure);

        var result = await scenario.RefundAsync();

        result.Success.ShouldBeFalse();
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Received);
        (await scenario.LoadDetailAsync()).ManualAmountDue.ShouldBe(0m);
    }
}
