using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A refund whose answer was lost counts as made, whoever asks for the next one, until the gateway or staff say what
/// became of it.
/// </summary>
[Collection("Integration Tests")]
public class UnconfirmedRefundTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public UnconfirmedRefundTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondRefund_WithAKeyOfItsOwn_IsNotSent(bool gatewayRecognisesKeys)
    {
        var (gateway, payment) = await PayAsync(gatewayRecognisesKeys);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);

        var first = await RefundAsync(payment, 40m, "first");
        var second = await RefundAsync(payment, 40m, "second");

        first.IsOutcomeUnknown.ShouldBeTrue();
        second.Success.ShouldBeFalse();
        Text(second).ShouldContain("got no clear answer");
        gateway.TotalRefunded.ShouldBe(40m);
        gateway.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheOtherPaymentOfTheOrder_IsNotRefundedInItsPlace()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var payments = await CreatePaymentsAsync(50m, 50m);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payments[0], 40m, "first");

        (await RefundAsync(payments[1], 40m, "second")).Success.ShouldBeFalse();

        gateway.TotalRefunded.ShouldBe(40m);
    }

    [Fact]
    public async Task ARefundWithoutAKey_StillCounts()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);

        await RefundAsync(payment, 40m, key: null);
        (await RefundAsync(payment, 40m, key: null)).Success.ShouldBeFalse();

        gateway.TotalRefunded.ShouldBe(40m);
        gateway.Requests.Single().IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task TheSameRefundAgain_IsSentWithItsKey_WhenTheGatewayRecognisesIt()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");

        var again = await RefundAsync(payment, 40m, "first");

        again.Success.ShouldBeTrue(Text(again));
        gateway.Requests.Count.ShouldBe(2);
        gateway.TotalRefunded.ShouldBe(40m);
        (await PreviewAsync(payment)).UnconfirmedRefunds.ShouldBeEmpty();
        (await RefundsAsync(payment)).ShouldBe([40m]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 56)]
    public async Task TheSameRefundAgain_IsNotSent_WhenTheGatewayCouldPayItTwice(bool gatewayRecognisesKeys, int minutesLater)
    {
        var (gateway, payment) = await PayAsync(gatewayRecognisesKeys);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");
        await AgeAsync(payment, TimeSpan.FromMinutes(minutesLater));

        var again = await RefundAsync(payment, 40m, "first");

        again.IsOutcomeUnknown.ShouldBeTrue();
        gateway.Requests.Count.ShouldBe(1);
        (await PreviewAsync(payment)).UnconfirmedRefunds.Single().CanSendAgain.ShouldBeFalse();
    }

    /// <summary>An error on the second try says nothing about the first.</summary>
    [Fact]
    public async Task ARefusalOfTheRepeat_DoesNotProveThatTheFirstWasNotMade()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        gateway.Answers.Enqueue(FakeRefundAnswer.Refused);
        await RefundAsync(payment, 40m, "first");

        (await RefundAsync(payment, 40m, "first")).IsOutcomeUnknown.ShouldBeTrue();

        (await RefundAsync(payment, 40m, "second")).Success.ShouldBeFalse();
        gateway.TotalRefunded.ShouldBe(40m);
    }

    [Fact]
    public async Task AClearRefusal_LeavesNothingToAnswer()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.Refused);

        var refused = await RefundAsync(payment, 40m, "first");
        var next = await RefundAsync(payment, 40m, "second");

        refused.IsOutcomeUnknown.ShouldBeFalse();
        Text(refused).ShouldContain("Provider refund failed");
        next.Success.ShouldBeTrue(Text(next));
        gateway.TotalRefunded.ShouldBe(40m);
    }

    [Fact]
    public async Task WhenTheGatewayReportsTheRefund_ItIsRecordedAndTheRestCanBeRefunded()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");

        await ReportAsync(payment, gateway.ReferenceOf("first"), 40m);

        var preview = await PreviewAsync(payment);
        preview.UnconfirmedRefunds.ShouldBeEmpty();
        preview.RefundableAmount.ShouldBe(60m);
        (await RefundAsync(payment, 60m, "rest")).Success.ShouldBeTrue();
        gateway.TotalRefunded.ShouldBe(100m);
        (await RefundsAsync(payment)).Order().ShouldBe([40m, 60m]);
    }

    /// <summary>The key of the refund is asked for again after the webhook recorded it.</summary>
    [Fact]
    public async Task WhenTheGatewayReportedTheRefund_TheSameRequestFindsIt()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");
        await ReportAsync(payment, gateway.ReferenceOf("first"), 40m);

        var again = await RefundAsync(payment, 40m, "first");

        again.Success.ShouldBeTrue(Text(again));
        gateway.Requests.Count.ShouldBe(1);
        (await RefundsAsync(payment)).ShouldBe([40m]);
    }

    [Fact]
    public async Task RecordedByStaff_IsNotRecordedAgainWhenTheGatewayReportsIt()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");

        var recorded = await ResolveAsync(payment, UnconfirmedRefundAction.RecordAsRefunded);
        await ReportAsync(payment, gateway.ReferenceOf("first"), 40m);

        recorded.Success.ShouldBeTrue(recorded.Messages.FirstOrDefault()?.Message);
        (await RefundsAsync(payment)).ShouldBe([40m]);
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.SingleAsync(p => p.ParentPaymentId == payment.Id)).TransactionId.ShouldBe(gateway.ReferenceOf("first"));
        gateway.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task RecordedInTheOrdinaryRefundForm_AnswersTheQuestionToo()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");

        var recorded = await Payments.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 40m,
            Reason = "Seen at the gateway",
            IdempotencyKey = "manual"
        });

        recorded.Success.ShouldBeTrue();
        var preview = await PreviewAsync(payment);
        preview.UnconfirmedRefunds.ShouldBeEmpty();
        preview.RefundableAmount.ShouldBe(60m);
    }

    [Fact]
    public async Task NotMade_MakesTheMoneyRefundableAgain()
    {
        var (gateway, payment) = await PayAsync(gatewayRecognisesKeys: false);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        await RefundAsync(payment, 40m, "first");
        (await PreviewAsync(payment)).RefundableAmount.ShouldBe(60m);

        (await ResolveAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded)).Success.ShouldBeTrue();

        (await PreviewAsync(payment)).RefundableAmount.ShouldBe(100m);
        (await RefundAsync(payment, 100m, "second")).Success.ShouldBeTrue();
        gateway.TotalRefunded.ShouldBe(100m);
    }

    [Fact]
    public async Task SendAgain_PaysOnce()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");

        var sent = await ResolveAsync(payment, UnconfirmedRefundAction.SendAgain);

        sent.Success.ShouldBeTrue(sent.Messages.FirstOrDefault()?.Message);
        gateway.TotalRefunded.ShouldBe(40m);
        gateway.Requests.Select(r => (r.IdempotencyKey, r.Reason)).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task TheAnswerOfAnOldWindow_ChangesNothing()
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");
        var shown = (await PreviewAsync(payment)).UnconfirmedRefunds.Single();
        await ReportAsync(payment, gateway.ReferenceOf("first"), 40m);

        var result = await ResolveAsync(payment, UnconfirmedRefundAction.RecordAsRefunded, shown);

        result.Success.ShouldBeFalse();
        (await RefundsAsync(payment)).ShouldBe([40m]);
    }

    /// <summary>The limit of 50 leaves no room for 40 more after a refund of 40 that may have been made.</summary>
    [Fact]
    public async Task TheRefundLimit_CountsIt_ButNotTwiceWhenItIsRecorded()
    {
        var user = RefundLimitedUser.Create("cap:50|invoice");
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first", user);

        var byHand = await Payments.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 30m,
            Reason = "Cash",
            AuthorizingUser = user
        });
        var recorded = await ResolveAsync(payment, UnconfirmedRefundAction.RecordAsRefunded, user: user);

        byHand.Success.ShouldBeFalse();
        recorded.Success.ShouldBeTrue(recorded.Messages.FirstOrDefault()?.Message);
    }

    /// <summary>With a limit of 50 for the order, "it was not made" about 40 that did go out would allow 40 more.</summary>
    [Fact]
    public async Task TheRefundLimit_HoldsWhenStaffSayThatTheRefundWasNotMade()
    {
        var user = RefundLimitedUser.Create("cap:50|invoice");
        var colleague = RefundLimitedUser.Create("cap:50|invoice");
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first", user);

        var own = await ResolveAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, user: user);
        (await PreviewAsync(payment, user)).UnconfirmedRefunds.Single().NotRefundedNeedsColleague.ShouldBeTrue();
        (await PreviewAsync(payment, colleague)).UnconfirmedRefunds.Single().NotRefundedNeedsColleague.ShouldBeFalse();
        var ofColleague = await ResolveAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, user: colleague);
        var again = await RefundAsync(payment, 40m, "second", user);

        own.Success.ShouldBeFalse();
        own.Messages.Single().Message!.ShouldContain("Someone else who may refund payments");
        ofColleague.Success.ShouldBeTrue(ofColleague.Messages.FirstOrDefault()?.Message);
        again.Success.ShouldBeFalse();
        gateway.TotalRefunded.ShouldBe(40m);
        (await RefundAsync(payment, 10m, "third", user)).Success.ShouldBeTrue();
        // Only the user who started it is held to it
        (await RefundAsync(payment, 40m, "fourth", colleague)).Success.ShouldBeTrue();
    }

    /// <summary>The refund went out, so it counted as made, and then the gateway could not say how it ended.</summary>
    [Fact]
    public async Task TheRefundLimit_AlsoHoldsForARefundThatEndedUnclear()
    {
        var user = RefundLimitedUser.Create("cap:50|invoice");
        var (gateway, payment) = await PayAsync();
        await RefundAsync(payment, 40m, "first", user);
        await ReportFailureAsync(payment, gateway.ReferenceOf("first"), isOutcomeUnknown: true);

        (await ResolveAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, user: user)).Success.ShouldBeFalse();
        (await ResolveAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded)).Success.ShouldBeTrue();
        (await RefundAsync(payment, 40m, "second", user)).Success.ShouldBeFalse();

        // The gateway confirms it after all, so the limit is free again
        await ReportFailureAsync(payment, gateway.ReferenceOf("first"), isOutcomeUnknown: false);
        (await RefundAsync(payment, 40m, "third", user)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task AUserWithoutALimit_CanAnswerForTheirOwnRefund()
    {
        var user = RefundLimitedUser.Create(MerchelloRefundCapGranularPermission.UnlimitedToken);
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        await RefundAsync(payment, 40m, "first", user);

        (await PreviewAsync(payment, user)).UnconfirmedRefunds.Single().NotRefundedNeedsColleague.ShouldBeFalse();
        (await ResolveAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, user: user)).Success.ShouldBeTrue();
        (await RefundAsync(payment, 100m, "second", user)).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRefundLimit_HoldsOnAReturnToo(bool isCancelled)
    {
        var user = RefundLimitedUser.Create("cap:50|invoice");
        var gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: false);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(40m, [("card", 100m)]);
        await scenario.Returns.ProcessRefundAsync(new() { ReturnId = scenario.ReturnId, AuthorizingUser = user });

        var own = await AnswerAsync(user);
        var ofColleague = await AnswerAsync(isCancelled ? RefundLimitedUser.Create("cap:50|invoice") : null);
        await RefundAsync(scenario.Payments.Single(), 40m, "order-page", user);

        own.Success.ShouldBeFalse();
        own.Messages.First().Message!.ShouldContain("Someone else who may refund payments");
        ofColleague.Success.ShouldBeTrue(ofColleague.Messages.FirstOrDefault()?.Message);
        gateway.Requests.Count.ShouldBe(isCancelled ? 1 : 2);

        Task<CrudResult<Return>> AnswerAsync(IUser? answering) => isCancelled
            ? scenario.Returns.CancelReturnAsync(new() { ReturnId = scenario.ReturnId, Reason = "Mistake", RefundsNotMade = [1], AuthorizingUser = answering })
            : scenario.Returns.ProcessRefundAsync(new()
            {
                ReturnId = scenario.ReturnId,
                AuthorizingUser = answering,
                UnconfirmedRefunds = [new UnconfirmedRefundDecision(1, UnconfirmedRefundAction.TreatAsNotRefunded)]
            });
    }

    /// <summary>The order page may have refunded the goods already. They are not paid a second time as store credit.</summary>
    [Fact]
    public async Task StoreCredit_IsNotGivenForMoneyThatMayHaveGoneBack()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 80m)]);
        await RefundAsync(scenario.Payments.Single(), 50m, "order-page");

        var tooMuch = await scenario.Returns.ProcessRefundAsync(new() { ReturnId = scenario.ReturnId, ReturnTypeOverride = ReturnType.StoreCredit });
        var whatIsLeft = await scenario.Returns.ProcessRefundAsync(new()
        {
            ReturnId = scenario.ReturnId,
            ReturnTypeOverride = ReturnType.StoreCredit,
            OverrideRefundAmount = 30m
        });

        tooMuch.Success.ShouldBeFalse();
        whatIsLeft.Success.ShouldBeTrue(whatIsLeft.Messages.FirstOrDefault()?.Message);
        await using var db = _fixture.CreateDbContext();
        (await db.GiftCards.ToListAsync()).Sum(c => c.CurrentBalance).ShouldBe(30m);
    }

    /// <summary>
    /// The tax handler and the reminders save the whole extended data of an invoice that they read a while ago, without
    /// waiting for anyone. The refund that was sent in between must still be there.
    /// </summary>
    [Fact]
    public async Task WhoSavesAnOlderCopyOfTheOrder_DoesNotForgetTheRefund()
    {
        var (gateway, payment) = await PayAsync(gatewayRecognisesKeys: false);
        await using var db = _fixture.CreateDbContext();
        if (!OrderRowLock.IsSqlServer(db))
        {
            // A write scope on SQLite keeps every other writer out, so nobody has an older copy
            return;
        }

        var olderCopy = await db.Invoices.SingleAsync(i => i.Id == payment.InvoiceId);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first");

        olderCopy.ExtendedData = new Dictionary<string, object>(olderCopy.ExtendedData) { ["TaxProviderTransactionId"] = "tax_1" };
        await db.SaveChangesAsync();

        await using var fresh = _fixture.CreateDbContext();
        var invoice = await fresh.Invoices.SingleAsync(i => i.Id == payment.InvoiceId);
        RefundAttempts.GetOpen(invoice).ShouldHaveSingleItem().Amount.ShouldBe(40m);
        invoice.ExtendedData.ShouldContainKey("TaxProviderTransactionId");
        (await RefundAsync(payment, 40m, "second")).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ARefundOfAReturn_KeepsTheOrderPageFromRefundingTheSameMoney()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 100m)]);
        await scenario.RefundAsync();
        var payment = scenario.Payments.Single();

        (await RefundAsync(payment, 50m, "order-page")).Success.ShouldBeFalse();

        gateway.TotalRefunded.ShouldBe(50m);
        var shown = (await PreviewAsync(payment)).UnconfirmedRefunds.Single();
        shown.IsReturnRefund.ShouldBeTrue();
        (await ResolveAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, shown)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ARefundOfAReturnThatWasNotMade_IsSentAfterStaffSaidSo()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: false);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();

        var again = await scenario.Returns.ProcessRefundAsync(new()
        {
            ReturnId = scenario.ReturnId,
            UnconfirmedRefunds = [new UnconfirmedRefundDecision(1, UnconfirmedRefundAction.TreatAsNotRefunded)]
        });

        again.Success.ShouldBeTrue(again.Messages.FirstOrDefault()?.Message);
        gateway.TotalRefunded.ShouldBe(50m);
        (await PreviewAsync(scenario.Payments.Single())).UnconfirmedRefunds.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelledReturnWhoseRefundWasNotMade_LeavesTheMoneyRefundable()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();

        var cancelled = await scenario.Returns.CancelReturnAsync(new() { ReturnId = scenario.ReturnId, Reason = "Mistake", RefundsNotMade = [1] });

        cancelled.Success.ShouldBeTrue(cancelled.Messages.FirstOrDefault()?.Message);
        (await RefundAsync(scenario.Payments.Single(), 50m, "order-page")).Success.ShouldBeTrue();
        gateway.TotalRefunded.ShouldBe(50m);
    }

    /// <summary>Merchello 2.14.2 left the return in Processing and saved nothing about its refund.</summary>
    [Fact]
    public async Task AReturnThatAnOlderVersionLeftBehind_KeepsTheOrderPageFromRefunding()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await _fixture.DbContext.Returns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReturnStatus.Processing));

        var refund = await RefundAsync(scenario.Payments.Single(), 50m, "order-page");

        refund.Success.ShouldBeFalse();
        gateway.Requests.ShouldBeEmpty();
        (await PreviewAsync(scenario.Payments.Single())).UnconfirmedReturn.ShouldNotBeNull();
    }

    [Fact]
    public async Task ErasingTheCustomer_RemovesTheReasonAndKeepsTheRest()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        var payment = scenario.Payments.Single();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "first", reason: "Alice called");

        var erased = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = scenario.Invoice.CustomerId,
            Reason = "Customer request",
            AllowEraseWithOpenOrders = true,
            ActorUserName = "Tester"
        });

        erased.Success.ShouldBeTrue(erased.Messages.FirstOrDefault()?.Message);
        await using var db = _fixture.CreateDbContext();
        var attempt = RefundAttempts.GetOpen(await db.Invoices.SingleAsync(i => i.Id == payment.InvoiceId)).Single();
        attempt.Amount.ShouldBe(40m);
        attempt.Reason.ShouldBeNull();
    }

    [Fact]
    public async Task FiveRefundsAtOnce_OnTwoServers_NeverPayBackMoreThanWasPaid()
    {
        var (gateway, payment) = await PayAsync();

        await Task.WhenAll(Enumerable.Range(0, 5).Select(i => OtherServer.RunAsync(async () =>
        {
            using var scope = _fixture.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IPaymentService>().ProcessRefundAsync(new ProcessRefundParameters
            {
                PaymentId = payment.Id,
                Amount = 60m,
                Reason = "Damaged",
                IdempotencyKey = $"click-{i}"
            });
        })));

        gateway.TotalRefunded.ShouldBe(60m);
        (await RefundsAsync(payment)).ShouldBe([60m]);
    }

    private IPaymentService Payments => _fixture.GetService<IPaymentService>();

    private async Task<(FakeRefundGateway Gateway, Payment Payment)> PayAsync(bool gatewayRecognisesKeys = true) =>
        (FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: gatewayRecognisesKeys), (await CreatePaymentsAsync(100m))[0]);

    private async Task<List<Payment>> CreatePaymentsAsync(params decimal[] amounts)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: amounts.Sum());
        invoice.StoreCurrencyCode = invoice.CurrencyCode;
        List<Payment> payments = [];
        foreach (var amount in amounts)
        {
            var payment = data.CreatePayment(invoice, amount, currencyCode: invoice.CurrencyCode);
            payment.PaymentProviderAlias = "card";
            payment.TransactionId = $"card_{Guid.NewGuid():N}";
            payments.Add(payment);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return payments;
    }

    private async Task<PaymentRefundResult> RefundAsync(Payment payment, decimal amount, string? key, IUser? user = null, string reason = "Damaged") =>
        (await Payments.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = amount,
            Reason = reason,
            IdempotencyKey = key,
            AuthorizingUser = user
        })).ShouldBeAssignableTo<PaymentRefundResult>()!;

    private async Task<RefundPreviewDto> PreviewAsync(Payment payment, IUser? user = null) =>
        (await Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id, ViewingUser = user })).ResultObject!;

    private async Task ReportFailureAsync(Payment payment, string refundTransactionId, bool isOutcomeUnknown) =>
        (await Payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = refundTransactionId,
            OriginalTransactionId = payment.TransactionId,
            IsOutcomeUnknown = isOutcomeUnknown
        })).Success.ShouldBeTrue();

    private async Task<CrudResult<Payment?>> ResolveAsync(
        Payment payment,
        UnconfirmedRefundAction action,
        UnconfirmedRefundDto? refund = null,
        IUser? user = null)
    {
        refund ??= (await PreviewAsync(payment)).UnconfirmedRefunds.Single();
        return await _fixture.GetService<IUnconfirmedRefundService>().ResolveAsync(new ResolveUnconfirmedRefundParameters
        {
            PaymentId = refund.PaymentId,
            RefundId = refund.Id,
            Action = action,
            AuthorizingUser = user
        });
    }

    private async Task ReportAsync(Payment payment, string refundTransactionId, decimal amount) =>
        (await Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = refundTransactionId,
            OriginalTransactionId = payment.TransactionId,
            Amount = amount,
            CurrencyCode = payment.CurrencyCode,
            WebhookEventId = $"evt_{refundTransactionId}"
        })).Success.ShouldBeTrue();

    private async Task AgeAsync(Payment payment, TimeSpan age)
    {
        var invoice = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == payment.InvoiceId);
        var attempt = RefundAttempts.GetOpen(invoice).Single();
        RefundAttempts.Save(invoice, attempt with { StartedUtc = attempt.StartedUtc - age, SentUtc = attempt.SentUtc - age });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<List<decimal>> RefundsAsync(Payment payment)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Payments.Where(p => p.ParentPaymentId == payment.Id && p.PaymentSuccess).ToListAsync()).Select(p => Math.Abs(p.Amount)).ToList();
    }

    private static string Text(PaymentRefundResult result) => result.Messages.FirstOrDefault()?.Message ?? string.Empty;
}
