using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>
/// A refund without a clear answer is never paid twice, never forgotten, and always counts against the limits.
/// </summary>
[Collection("Integration Tests")]
public class ReturnRefundSafetyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnRefundSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ProcessRefund_WhenTheGatewayDoesNotRecogniseARepeat_IsSentAgainOnlyAfterStaffChecked()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: false);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();

        var again = await scenario.RefundAsync();

        again.Success.ShouldBeFalse();
        again.Messages.First().Message!.ShouldContain("could pay it twice");
        gateway.Requests.Count.ShouldBe(1);
        (await scenario.LoadDetailAsync()).Refunds.Single().CanSendAgain.ShouldBeFalse();

        var recorded = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            UnconfirmedRefunds = [new UnconfirmedRefundDecision(1, UnconfirmedRefundAction.RecordAsRefunded)]
        });

        recorded.Success.ShouldBeTrue(recorded.Messages.FirstOrDefault()?.Message);
        gateway.TotalRefunded.ShouldBe(50m);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
    }

    [Fact]
    public async Task ProcessRefund_WhenTheGatewayMayHaveForgottenTheKey_IsNotSentAgain()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();
        (await scenario.LoadDetailAsync()).Refunds.Single().CanSendAgain.ShouldBeTrue();
        await scenario.AgeRefundsAsync(TimeSpan.FromHours(1));

        (await scenario.RefundAsync()).Success.ShouldBeFalse();

        gateway.Requests.Count.ShouldBe(1);
        (await scenario.LoadDetailAsync()).Refunds.Single().CanSendAgain.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessRefund_AfterTheCustomerWasErased_StillFinishesTheWholeRefund()
    {
        FakeRefundGateway.Register(_fixture, "good");
        FakeRefundGateway.Register(_fixture, "bad").Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("good", 60m), ("bad", 40m)]);
        await scenario.RefundAsync();
        var ret = await _fixture.DbContext.Returns.SingleAsync(r => r.Id == scenario.ReturnId);
        ret.ExtendedData = new Dictionary<string, object>(ret.ExtendedData) { ["Note"] = "Call Alice" };
        await _fixture.DbContext.SaveChangesAsync();

        var erased = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = scenario.Invoice.CustomerId,
            Reason = "Customer request",
            AllowEraseWithOpenOrders = true,
            ActorUserName = "Tester"
        });

        erased.Success.ShouldBeTrue(erased.Messages.FirstOrDefault()?.Message);
        (await scenario.LoadAsync()).ExtendedData.Keys.ShouldBe([ReturnRefundPlans.ExtendedDataKey]);
        // The reason is gone, so the same request cannot be sent again: staff have to look at the gateway
        (await scenario.RefundAsync()).Success.ShouldBeFalse();
        var unconfirmed = (await scenario.LoadDetailAsync()).Refunds.Single(r => r.Status == ReturnRefundPartStatus.Unconfirmed);
        var result = await scenario.DecideAsync(UnconfirmedRefundAction.TreatAsNotRefunded, number: unconfirmed.Number);
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        (await scenario.LoadAsync()).RefundAmount.ShouldBe(100m);
        (await scenario.LoadRefundsAsync()).Sum(r => r.Amount).ShouldBe(-100m);
    }

    [Theory]
    [InlineData(ReturnType.Refund)]
    [InlineData(ReturnType.StoreCredit)]
    public async Task ProcessRefund_WithALimitPerInvoice_CountsAnUnconfirmedRefundOfAnotherReturn(ReturnType type)
    {
        FakeRefundGateway.Register(_fixture, "card").Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(200m, [("card", 200m)]);
        await scenario.RefundAsync(60m);
        var other = await scenario.AddReturnAsync();

        var result = await scenario.CreateService(scenario.CreateRefundAuthorization()).ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = other,
            OverrideRefundAmount = 60m,
            ReturnTypeOverride = type,
            AuthorizingUser = RefundLimitedUser.Create("cap:100|invoice")
        });

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessRefund_WithALimitEqualToTheWhole_IsNotStoppedByRoundingOfTheParts()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        // 3 x 0.55 EUR at 0.9 = 0.495 -> 0.50 (or 0.49) each; 1.65 at 0.9 = 1.485 -> 1.49 (or 1.48)
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(1.65m, [("card", 0.55m), ("card", 0.55m), ("card", 0.55m)], invoice: i =>
        {
            i.CurrencyCode = "EUR";
            i.StoreCurrencyCode = "GBP";
            i.PricingExchangeRate = 0.9m;
        });

        var result = await scenario.CreateService(scenario.CreateRefundAuthorization()).ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            AuthorizingUser = RefundLimitedUser.Create("cap:1.49|invoice")
        });

        result.Success.ShouldBeTrue($"{result.Messages.FirstOrDefault()?.Message} | refunded {card.TotalRefunded}");
    }

    [Fact]
    public async Task ProcessRefund_OfTwoReturnsWithTheSameAmount_NeverCountsOneRefundTwice()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        card.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 100m)]);
        await scenario.RefundAsync(50m);
        var other = await scenario.AddReturnAsync();
        await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = other, OverrideRefundAmount = 50m });
        await scenario.ReceiveRefundWebhookAsync(card.ReferenceOf($"return-refund-{scenario.ReturnId:N}"), scenario.Payments[0], 50m);

        // Staff finish the second return first
        await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = other });
        await scenario.RefundAsync();

        var returns = await _fixture.DbContext.Returns.AsNoTracking().Where(r => r.InvoiceId == scenario.Invoice.Id).ToListAsync();
        var claimed = returns.Where(r => r.Status == ReturnStatus.Completed).Sum(r => r.RefundAmount);
        claimed.ShouldBeLessThanOrEqualTo(card.TotalRefunded);
    }

    /// <summary>The process stops before (1) or after (2) the money moved.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task ProcessRefund_WhenTheReturnCannotBeSavedAfterTheMoneyMoved_IsFinishedLaterWithoutPayingAgain(int failingWrite)
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var voucher = FakeRefundGateway.Register(_fixture, "voucher");
        voucher.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), ("voucher", 30m)]);
        var scopes = InterceptedScopeProviderFactory.Create(_fixture,
            [new FailingCommandInterceptor("merchelloReturns", failingWrite, () => throw new TimeoutException("stopped"))]);
        var service = ActivatorUtilities.CreateInstance<ReturnService>(_fixture.GetService<IServiceProvider>(), scopes);

        await Should.ThrowAsync<Exception>(() => service.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId }));
        (failingWrite == 1 ? card.RefundCount == 0 : card.RefundCount == 1).ShouldBeTrue();
        await scenario.ExpireClaimAsync();
        if (failingWrite == 2)
        {
            (await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "x", RefundsNotMade = [1] })).Success.ShouldBeFalse();
        }

        await scenario.RefundAsync();
        if ((await scenario.LoadAsync()).Status != ReturnStatus.Completed)
        {
            await scenario.RefundAsync();
        }

        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
        (await scenario.LoadAsync()).RefundAmount.ShouldBe(100m);
        (card.TotalRefunded + voucher.TotalRefunded).ShouldBe(100m);
        (await scenario.LoadRefundsAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task ProcessRefund_AtTheSameMomentAsARefundFromTheOrderPage_NeverPaysMoreThanWasPaid()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), ("card", 30m)]);
        var paymentId = scenario.Payments[0].Id;

        await Task.WhenAll(
            Task.Run(() => scenario.InScopeAsync(r => r.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId }))),
            Task.Run(async () =>
            {
                using var scope = _fixture.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IPaymentService>().ProcessRefundAsync(
                    new ProcessRefundParameters { PaymentId = paymentId, Amount = 50m, Reason = "x", IdempotencyKey = "order-page" });
            }));

        card.TotalRefunded.ShouldBeLessThanOrEqualTo(100m);
        card.RefundedFor(paymentId).ShouldBeLessThanOrEqualTo(70m);
        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBeOneOf(ReturnStatus.Completed, ReturnStatus.Received);
    }

    [Fact]
    public async Task ProcessRefund_ClickedManyTimesAtOnceOnTwoReturns_NeverPaysMoreThanEachIsWorth()
    {
        for (var round = 0; round < 6; round++)
        {
            _fixture.ResetDatabase();
            _fixture.ResetMocks();
            var a = FakeRefundGateway.Register(_fixture, "a");
            var b = FakeRefundGateway.Register(_fixture, "b");
            var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("a", 45m), ("b", 35m), ("manual", 20m)]);
            var other = await scenario.AddReturnAsync();
            var calls = Enumerable.Range(0, 6).Select(i => Task.Run(() => scenario.InScopeAsync(r => r.ProcessRefundAsync(new ProcessReturnRefundParameters
            {
                ReturnId = i % 2 == 0 ? scenario.ReturnId : other,
                OverrideRefundAmount = i % 2 == 0 ? 70m : 30m,
                IsManualRefund = i == 5
            }))));
            await Task.WhenAll(calls);

            var refunds = await scenario.LoadRefundsAsync();
            foreach (var (id, worth) in new[] { (scenario.ReturnId, 70m), (other, 30m) })
            {
                refunds.Where(p => p.IdempotencyKey!.StartsWith($"return-refund-{id:N}")).Sum(p => -p.Amount).ShouldBeLessThanOrEqualTo(worth);
            }

            (a.TotalRefunded + b.TotalRefunded).ShouldBeLessThanOrEqualTo(80m);
            var returns = await _fixture.DbContext.Returns.AsNoTracking().ToListAsync();
            foreach (var ret in returns.Where(r => r.Status == ReturnStatus.Completed))
            {
                refunds.Where(p => p.IdempotencyKey!.StartsWith($"return-refund-{ret.Id:N}")).Sum(p => -p.Amount).ShouldBe(ret.RefundAmount);
            }
        }
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("credit")]
    [InlineData("other payment")]
    [InlineData("cancel")]
    public async Task ProcessRefund_AfterAClearRefusal_CanBeFinishedInEveryWay(string way)
    {
        var bad = FakeRefundGateway.Register(_fixture, "bad");
        bad.Answers.Enqueue(FakeRefundAnswer.Failure);
        var good = FakeRefundGateway.Register(_fixture, "good");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("bad", 60m), ("good", 40m)]);
        await scenario.RefundAsync(40m);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Processing);
        IReadOnlyList<UnconfirmedRefundDecision> notMade = [new(1, UnconfirmedRefundAction.TreatAsNotRefunded)];

        var result = way switch
        {
            "manual" => await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, IsManualRefund = true, UnconfirmedRefunds = notMade }),
            "credit" => await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, ReturnTypeOverride = ReturnType.StoreCredit, OverrideRefundAmount = 40m, UnconfirmedRefunds = notMade }),
            "other payment" => await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, PaymentId = scenario.Payments[1].Id, OverrideRefundAmount = 40m, UnconfirmedRefunds = notMade }),
            _ => await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "x", RefundsNotMade = [1] })
        };

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        (await scenario.LoadAsync()).Status.ShouldBe(way == "cancel" ? ReturnStatus.Cancelled : ReturnStatus.Completed);
        good.TotalRefunded.ShouldBe(way == "other payment" ? 40m : 0m);
    }
}
