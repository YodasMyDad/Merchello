using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// One refund action covers every payment of the order.
/// </summary>
[Collection("Integration Tests")]
public class ReturnRefundTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnRefundTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ProcessRefund_LargerThanAnyPayment_RefundsTheLargestPaymentFirst()
    {
        var giftCards = FakeRefundGateway.Register(_fixture, "gift-card");
        var cards = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100.88m, [("gift-card", 30m), ("card", 70.88m)]);

        var result = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId });

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        cards.TotalRefunded.ShouldBe(70.88m);
        giftCards.TotalRefunded.ShouldBe(30m);
        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBe(ReturnStatus.Completed);
        ret.RefundAmount.ShouldBe(100.88m);
        var refunds = await scenario.LoadRefundsAsync();
        refunds.Count.ShouldBe(2);
        refunds.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(2);
        ret.RefundPaymentId.ShouldBe(refunds.Single(r => r.Amount == -70.88m).Id);
    }

    [Fact]
    public async Task ProcessRefund_OfLessThanEverything_LeavesTheSmallestPaymentAlone()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 20m), ("card", 45m), ("card", 35m)]);

        var result = await RefundAsync(scenario, amount: 60m);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        gateway.RefundedFor(scenario.Payments[1].Id).ShouldBe(45m);
        gateway.RefundedFor(scenario.Payments[2].Id).ShouldBe(15m);
        gateway.RefundedFor(scenario.Payments[0].Id).ShouldBe(0m);
    }

    [Fact]
    public async Task ProcessRefund_WithOneChosenPayment_NeverTouchesTheOthers()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 30m), ("card", 70m)]);

        var tooMuch = await RefundAsync(scenario, paymentId: scenario.Payments[0].Id);
        var result = await RefundAsync(scenario, amount: 30m, paymentId: scenario.Payments[0].Id);

        tooMuch.Success.ShouldBeFalse();
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        gateway.RefundedFor(scenario.Payments[0].Id).ShouldBe(30m);
        gateway.RefundCount.ShouldBe(1);
    }

    [Fact]
    public async Task ProcessRefund_WhenOnePaymentCanOnlyBeRefundedInFull_UsesItInFullOrNotAtAll()
    {
        var whole = FakeRefundGateway.Register(_fixture, "whole", supportsPartialRefunds: false);
        var cards = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("whole", 40m), ("card", 60m)]);

        var result = await RefundAsync(scenario, amount: 80m);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        whole.TotalRefunded.ShouldBe(40m);
        cards.TotalRefunded.ShouldBe(40m);
    }

    [Fact]
    public async Task ProcessRefund_WhenItCannotBeDivided_RefundsNothing()
    {
        var whole = FakeRefundGateway.Register(_fixture, "whole", supportsPartialRefunds: false);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("whole", 100m)]);

        var result = await RefundAsync(scenario, amount: 80m);

        result.Success.ShouldBeFalse();
        whole.Requests.ShouldBeEmpty();
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Received);
    }

    [Theory]
    [InlineData(nameof(FakeRefundAnswer.Failure))]
    [InlineData(nameof(FakeRefundAnswer.LostAfterRefund))]
    [InlineData(nameof(FakeRefundAnswer.LostBeforeRefund))]
    public async Task ProcessRefund_WhenOnePaymentGetsNoClearAnswer_KeepsTheOther_AndARepeatSendsOnlyThatOneWithTheSameKey(string answer)
    {
        var first = FakeRefundGateway.Register(_fixture, "first");
        var second = FakeRefundGateway.Register(_fixture, "second");
        first.Answers.Enqueue(Enum.Parse<FakeRefundAnswer>(answer));
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("first", 70m), ("second", 30m)]);

        var failed = await RefundAsync(scenario);

        failed.Success.ShouldBeFalse();
        failed.Messages.First().Message!.ShouldContain(scenario.Payments[0].TransactionId!);
        second.TotalRefunded.ShouldBe(30m);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Processing);
        var detail = await DetailAsync(scenario);
        detail.RefundedAmount.ShouldBe(30m);
        detail.OpenRefundAmount.ShouldBe(70m);
        detail.HasUnconfirmedRefund.ShouldBeTrue();
        detail.CanCancel.ShouldBeFalse();
        detail.Refunds.Select(r => r.Status).ShouldBe([ReturnRefundPartStatus.Unconfirmed, ReturnRefundPartStatus.Refunded]);

        var repeated = await RefundAsync(scenario);

        repeated.Success.ShouldBeTrue(repeated.Messages.FirstOrDefault()?.Message);
        first.Requests.Count.ShouldBe(2);
        first.Requests.Select(r => (r.IdempotencyKey, r.Amount)).Distinct().Count().ShouldBe(1);
        first.TotalRefunded.ShouldBe(70m);
        second.Requests.Count.ShouldBe(1);
        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBe(ReturnStatus.Completed);
        ret.RefundAmount.ShouldBe(100m);
    }

    [Fact]
    public async Task ProcessRefund_WhenStaffSawTheRefundAtTheGateway_RecordsItWithoutSendingIt()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await RefundAsync(scenario);

        var result = await RefundAsync(scenario, decision: UnconfirmedRefundAction.RecordAsRefunded);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        gateway.Requests.Count.ShouldBe(1);
        (await scenario.LoadRefundsAsync()).Single().Amount.ShouldBe(-50m);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
    }

    [Fact]
    public async Task ProcessRefund_WhenStaffSayItWasNotMade_SendsANewRefundWithANewKey()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await RefundAsync(scenario);

        var result = await RefundAsync(scenario, decision: UnconfirmedRefundAction.TreatAsNotRefunded);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        gateway.Requests.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(2);
        gateway.TotalRefunded.ShouldBe(50m);
    }

    [Fact]
    public async Task ProcessRefund_WithAnUnconfirmedRefund_AllowsNoOtherSettlementUntilStaffChecked()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await RefundAsync(scenario);

        var credit = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            ReturnTypeOverride = ReturnType.StoreCredit
        });
        var manual = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            IsManualRefund = true
        });

        credit.Success.ShouldBeFalse();
        manual.Success.ShouldBeFalse();
        (await scenario.LoadRefundsAsync()).ShouldBeEmpty();
        (await _fixture.DbContext.GiftCards.CountAsync()).ShouldBe(0);
        gateway.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ProcessRefund_ThatWasStartedByAnOlderVersion_IsNeverSentAgainWithoutAnAnswer()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await _fixture.DbContext.Returns.Where(r => r.Id == scenario.ReturnId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReturnStatus.Processing));
        (await DetailAsync(scenario)).Refunds.Single().Status.ShouldBe(ReturnRefundPartStatus.Unconfirmed);

        var result = await RefundAsync(scenario);

        result.Success.ShouldBeFalse();
        result.Messages.First().Message!.ShouldContain("started before Merchello was updated");
        gateway.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessRefund_WhenTheGatewayReportsTheLostRefundLater_FinishesWithoutSendingIt()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await RefundAsync(scenario);
        _fixture.DbContext.Payments.Add(new Payment
        {
            InvoiceId = scenario.Invoice.Id,
            ParentPaymentId = scenario.Payments[0].Id,
            Amount = -50m,
            CurrencyCode = "GBP",
            PaymentType = PaymentType.Refund,
            PaymentSuccess = true,
            PaymentProviderAlias = "card",
            TransactionId = "re_from_webhook",
            DateCreated = DateTime.UtcNow
        });
        await _fixture.DbContext.SaveChangesAsync();
        (await DetailAsync(scenario)).HasUnconfirmedRefund.ShouldBeFalse();

        var result = await RefundAsync(scenario);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        gateway.Requests.Count.ShouldBe(1);
        (await scenario.LoadRefundsAsync()).Count.ShouldBe(1);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
    }

    [Fact]
    public async Task ProcessRefund_ThatFinishedOnlyPartly_CanBeFinishedAtTheRefundedAmount()
    {
        FakeRefundGateway.Register(_fixture, "good");
        var bad = FakeRefundGateway.Register(_fixture, "bad");
        bad.Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("good", 60m), ("bad", 40m)]);
        await RefundAsync(scenario);

        var result = await RefundAsync(scenario, amount: 60m, decision: UnconfirmedRefundAction.TreatAsNotRefunded, number: 2);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        bad.Requests.Count.ShouldBe(1);
        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBe(ReturnStatus.Completed);
        ret.RefundAmount.ShouldBe(60m);
    }

    [Fact]
    public async Task ProcessRefund_WhenAGiftCardRefuses_KnowsThatNothingWasRefunded()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "gift-card");
        gateway.Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("gift-card", 50m)]);

        (await RefundAsync(scenario)).Success.ShouldBeFalse();

        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Received);
        var repeated = await RefundAsync(scenario);
        repeated.Success.ShouldBeTrue(repeated.Messages.FirstOrDefault()?.Message);
        gateway.Requests.Select(r => r.IdempotencyKey).Distinct().Count().ShouldBe(2);
        gateway.TotalRefunded.ShouldBe(50m);
    }

    [Theory]
    [InlineData("card", nameof(FakeRefundAnswer.Failure), true)]
    [InlineData("card", nameof(FakeRefundAnswer.LostAfterRefund), true)]
    [InlineData("card", nameof(FakeRefundAnswer.Success), false)]
    [InlineData("gift-card", nameof(FakeRefundAnswer.Failure), false)]
    public async Task PaymentRefund_SaysWhetherItsOutcomeIsUnknown(string alias, string answer, bool isUnknown)
    {
        FakeRefundGateway.Register(_fixture, alias).Answers.Enqueue(Enum.Parse<FakeRefundAnswer>(answer));
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [(alias, 50m)]);

        var result = await _fixture.GetService<Merchello.Core.Payments.Services.Interfaces.IPaymentService>().ProcessRefundAsync(
            new ProcessRefundParameters { PaymentId = scenario.Payments[0].Id, Amount = 50m, Reason = "Test", IdempotencyKey = "key" });

        result.ShouldBeOfType<PaymentRefundResult>().IsOutcomeUnknown.ShouldBe(isUnknown);
    }

    [Fact]
    public async Task ProcessRefund_WhenARefundIsStopped_ReceivesTheReturnAgainAndKeepsNoDoubt()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("unknown-gateway", 50m)]);
        _fixture.PaymentProviderManagerMock.Invocations.Clear();
        FakeRefundGateway.Register(_fixture, "unknown-gateway");
        var payments = new Mock<Merchello.Core.Payments.Services.Interfaces.IPaymentService>();
        var real = _fixture.GetService<Merchello.Core.Payments.Services.Interfaces.IPaymentService>();
        payments.Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns((CalculatePaymentStatusParameters x) => real.CalculatePaymentStatus(x));
        payments.Setup(p => p.PreviewRefundAsync(It.IsAny<PreviewRefundParameters>(), It.IsAny<CancellationToken>()))
            .Returns((PreviewRefundParameters x, CancellationToken token) => real.PreviewRefundAsync(x, token));
        var refused = new PaymentRefundResult();
        refused.Messages.Add(new Merchello.Core.Shared.Models.ResultMessage
        {
            Message = "Stopped by a rule.",
            ResultMessageType = Merchello.Core.Shared.Models.Enums.ResultMessageType.Error
        });
        payments.Setup(p => p.ProcessRefundAsync(It.IsAny<ProcessRefundParameters>(), It.IsAny<CancellationToken>())).ReturnsAsync(refused);
        var service = scenario.CreateService(payments.Object);

        var result = await service.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId });

        result.Messages.Single().Message.ShouldBe("Stopped by a rule.");
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Received);
        (await DetailAsync(scenario)).HasUnconfirmedRefund.ShouldBeFalse();
        (await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Mistake" })).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task ProcessRefund_ByTwoStaffMembersAtOnce_RefundsEveryPaymentOnce()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 60m), ("card", 40m)]);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => scenario.InScopeAsync(
            returns => returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId })))));

        gateway.Requests.Count.ShouldBe(2);
        gateway.TotalRefunded.ShouldBe(100m);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
    }

    [Fact]
    public async Task ProcessRefund_WithTheRateLockedOnTheInvoice_AddsUpTheStoreAmounts()
    {
        FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(
            100m,
            [("card", 70m), ("card", 30m)],
            invoice: i =>
            {
                i.CurrencyCode = "USD";
                i.StoreCurrencyCode = "GBP";
                i.PricingExchangeRate = 0.8m;
                i.TotalInStoreCurrency = 80m;
            });

        var result = await RefundAsync(scenario);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        var ret = await scenario.LoadAsync();
        ret.RefundAmount.ShouldBe(100m);
        ret.RefundAmountInStoreCurrency.ShouldBe(80m);
    }

    [Theory]
    [InlineData("cap:80")]
    [InlineData("cap:80|invoice")]
    public async Task ProcessRefund_OverTheRefundLimitInTotal_RefundsNothing(string cap)
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 60m), ("card", 40m)]);
        var service = scenario.CreateService(scenario.CreateRefundAuthorization());

        var refused = await service.ProcessRefundAsync(Capped(100m));
        var allowed = await service.ProcessRefundAsync(Capped(80m));

        refused.Success.ShouldBeFalse();
        allowed.Success.ShouldBeTrue(allowed.Messages.FirstOrDefault()?.Message);
        gateway.TotalRefunded.ShouldBe(80m);

        ProcessReturnRefundParameters Capped(decimal amount) => new()
        {
            ReturnId = scenario.ReturnId,
            OverrideRefundAmount = amount,
            AuthorizingUser = RefundLimitedUser.Create(cap)
        };
    }

    [Theory]
    [InlineData("cap:80", false)]
    [InlineData("cap:80|invoice", false)]
    [InlineData("cap:100", true)]
    [InlineData("cap:100|invoice", true)]
    public async Task ProcessRefund_WhenItIsRepeated_CountsTheWholeRefundOnce(string cap, bool isAllowed)
    {
        FakeRefundGateway.Register(_fixture, "good");
        FakeRefundGateway.Register(_fixture, "bad").Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("good", 60m), ("bad", 40m)]);
        await RefundAsync(scenario);

        var result = await scenario.CreateService(scenario.CreateRefundAuthorization()).ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            AuthorizingUser = RefundLimitedUser.Create(cap)
        });

        result.Success.ShouldBe(isAllowed, result.Messages.FirstOrDefault()?.Message);
    }

    [Fact]
    public async Task ProcessRefund_TellsListenersOnceAboutEveryRealEvent()
    {
        FakeRefundGateway.Register(_fixture, "good");
        var bad = FakeRefundGateway.Register(_fixture, "bad");
        bad.Answers.Enqueue(FakeRefundAnswer.Failure);
        bad.Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("good", 60m), ("bad", 40m)]);
        var publisher = new RecordingNotificationPublisher(_fixture.GetService<IMerchelloNotificationPublisher>());
        var payments = ActivatorUtilities.CreateInstance<Merchello.Core.Payments.Services.PaymentService>(_fixture.GetService<IServiceProvider>(), publisher);
        var service = scenario.CreateService(publisher, payments);

        for (var i = 0; i < 4; i++)
        {
            await service.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId });
        }

        var refunded = publisher.Published.OfType<ReturnRefundedNotification>().Single();
        refunded.RefundAmount.ShouldBe(100m);
        publisher.Published.OfType<ReturnStatusChangedNotification>().Select(n => (n.OldStatus, n.NewStatus))
            .ShouldBe([(ReturnStatus.Received, ReturnStatus.Processing), (ReturnStatus.Processing, ReturnStatus.Completed)]);
        publisher.Published.OfType<PaymentRefundedNotification>().Count().ShouldBe(2);
    }

    [Fact]
    public async Task ProcessRefund_WhileAnotherReturnMayHaveUsedThePayment_LeavesThatAmountAlone()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 100m)]);
        await RefundAsync(scenario, amount: 60m);
        var other = await scenario.AddReturnAsync();

        var result = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = other, OverrideRefundAmount = 50m });

        result.Success.ShouldBeFalse();
        gateway.Requests.Count.ShouldBe(1);
        (await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = other, OverrideRefundAmount = 40m })).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task ProcessRefund_WhenTheRequestIsCancelledAfterTheFirstPayment_StillRefundsTheRest()
    {
        using var request = new CancellationTokenSource();
        var first = FakeRefundGateway.Register(_fixture, "first");
        first.OnRefund = request.Cancel;
        var second = FakeRefundGateway.Register(_fixture, "second");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("first", 70m), ("second", 30m)]);

        var result = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId }, request.Token);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        second.TotalRefunded.ShouldBe(30m);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
    }

    private static Task<Merchello.Core.Shared.Models.CrudResult<Return>> RefundAsync(
        ReturnScenario scenario,
        decimal? amount = null,
        Guid? paymentId = null,
        UnconfirmedRefundAction? decision = null,
        int number = 1) =>
        scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            OverrideRefundAmount = amount,
            PaymentId = paymentId,
            UnconfirmedRefunds = decision.HasValue ? [new UnconfirmedRefundDecision(number, decision.Value)] : []
        });

    private static async Task<Merchello.Core.Returns.Dtos.ReturnDetailDto> DetailAsync(ReturnScenario scenario) =>
        await scenario.Returns.BuildReturnDetailDtoAsync((await scenario.Returns.GetReturnAsync(scenario.ReturnId))!);
}
