using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// A return whose money went back, or may have gone back, is not cancelled as if nothing happened.
/// </summary>
[Collection("Integration Tests")]
public class ReturnCancellationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnCancellationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task CancelReturn_WhenTheGatewayNeverAnsweredTheRefund_IsRefused()
    {
        var cards = FakeRefundGateway.Register(_fixture, "card");
        cards.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        (await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId })).Success.ShouldBeFalse();
        cards.TotalRefunded.ShouldBe(50m);

        var cancelled = await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Mistake" });

        cancelled.Success.ShouldBeFalse();
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Processing);
    }

    [Fact]
    public async Task CancelReturn_WhenTheRefundWasRecordedButTheReturnWasNotFinished_IsRefused()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("manual", 50m)]);
        var payment = scenario.Payments.Single();
        _fixture.DbContext.Payments.Add(new Payment
        {
            InvoiceId = scenario.Invoice.Id,
            ParentPaymentId = payment.Id,
            Amount = -50m,
            CurrencyCode = payment.CurrencyCode,
            PaymentType = PaymentType.Refund,
            PaymentSuccess = true,
            PaymentProviderAlias = "manual",
            IdempotencyKey = $"return-refund-{scenario.ReturnId:N}"
        });
        await _fixture.DbContext.SaveChangesAsync();

        var cancelled = await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Mistake" });

        cancelled.Success.ShouldBeFalse();
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Received);
    }

    [Fact]
    public async Task CancelReturn_AfterStaffCheckedTheGateway_IsAllowedAndLeavesNoDoubt()
    {
        FakeRefundGateway.Register(_fixture, "card").Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId });

        var cancelled = await scenario.Returns.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = scenario.ReturnId,
            Reason = "Mistake",
            RefundsNotMade = [1]
        });

        cancelled.Success.ShouldBeTrue(cancelled.Messages.FirstOrDefault()?.Message);
        var detail = await scenario.Returns.BuildReturnDetailDtoAsync(cancelled.ResultObject!);
        detail.Refunds.Single().Status.ShouldBe(ReturnRefundPartStatus.Failed);
        detail.RemainingUnsettledInvoiceAmount.ShouldBe(50m);
    }

    [Fact]
    public async Task CancelReturn_AfterOnePaymentWasRefunded_IsRefusedEvenWhenStaffConfirm()
    {
        FakeRefundGateway.Register(_fixture, "good");
        FakeRefundGateway.Register(_fixture, "bad").Answers.Enqueue(FakeRefundAnswer.Failure);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("good", 60m), ("bad", 40m)]);
        await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId });

        var cancelled = await scenario.Returns.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = scenario.ReturnId,
            Reason = "Mistake",
            RefundsNotMade = [1]
        });

        cancelled.Success.ShouldBeFalse();
        cancelled.Messages.Single().Message!.ShouldContain("60");
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Processing);
    }

    [Fact]
    public async Task CancelReturn_WhileItsRefundRunsOnAnotherServer_IsRefused()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("manual", 50m)]);
        await _fixture.DbContext.Returns.Where(r => r.Id == scenario.ReturnId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, ReturnStatus.Processing)
            .SetProperty(r => r.ConcurrencyStamp, "settle:other")
            .SetProperty(r => r.DateUpdated, DateTime.UtcNow));

        var cancelled = await scenario.Returns.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = scenario.ReturnId,
            Reason = "Mistake",
            RefundsNotMade = [1]
        });

        cancelled.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CancelReturn_AfterARefundFromTheOrderPage_CancelsAndSaysThatTheRefundStays()
    {
        FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        (await _fixture.GetService<IPaymentService>().ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = scenario.Payments[0].Id,
            Amount = 20m,
            Reason = "Goodwill"
        })).Success.ShouldBeTrue();

        var cancelled = await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Mistake" });

        cancelled.Success.ShouldBeTrue(cancelled.Messages.FirstOrDefault()?.Message);
        cancelled.Messages.Single().Message!.ShouldContain("20");
        (await scenario.Returns.BuildReturnDetailDtoAsync(cancelled.ResultObject!)).RefundedElsewhereAmount.ShouldBe(20m);
    }

    [Fact]
    public async Task CancelReturn_AfterStoreCreditWasIssuedButTheReturnWasNotFinished_IsRefused()
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("manual", 50m)]);
        (await _fixture.GetService<IGiftCardService>().CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "GBP",
            CardType = GiftCardType.StoreCredit,
            ActivateImmediately = true,
            ReturnId = scenario.ReturnId
        })).Success.ShouldBeTrue();

        var cancelled = await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Mistake" });

        cancelled.Success.ShouldBeFalse();
    }
}
