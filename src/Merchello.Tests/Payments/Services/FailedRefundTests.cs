using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A gateway accepts a refund and reports later that the money did not reach the customer.
/// </summary>
[Collection("Integration Tests")]
public class FailedRefundTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private readonly GatewayWebhookHarness _harness = new(fixture);
    private FakeRefundGateway _gateway = null!;
    private Invoice _invoice = null!;
    private Payment _payment = null!;

    public async Task InitializeAsync()
    {
        _gateway = FakeRefundGateway.Register(fixture, "card");
        _invoice = await _harness.CreateInvoiceAsync();
        _payment = await _harness.RecordAsync(_invoice, "card", "pay_1");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task FailedRefund_CountsNoMore_AndIsToldOnce()
    {
        await ReportRefundAsync("re_1", 40m);

        (await FailAsync("re_1")).Success.ShouldBeTrue();
        (await FailAsync("re_1")).Success.ShouldBeTrue();

        (await GetNetPaymentAsync()).ShouldBe(100m);
        var notification = _harness.Published.Published.OfType<PaymentRefundFailedNotification>().ShouldHaveSingleItem();
        notification.RefundAmount.ShouldBe(40m);
        notification.Reason.ShouldBe("account closed");
        (await GetNotesAsync()).Count(n => n.Contains("reissue the refund")).ShouldBe(1);
    }

    /// <summary>The gateway gave no ID when the refund was made, or staff recorded it by hand after a lost answer.</summary>
    [Fact]
    public async Task RefundRecordedWithoutTheIdOfTheGateway_IsFoundByItsAmount()
    {
        await ReportRefundAsync(RefundTransactionIds.MakeUp("evt_1"), 40m);
        await ReportRefundAsync("re_other", 25m);

        await FailAsync("re_1", 40m);
        await FailAsync("re_1", 40m);

        (await GetNetPaymentAsync()).ShouldBe(75m);
        (await GetNotesAsync()).Count(n => n.Contains("re_1")).ShouldBe(1);
    }

    [Theory]
    [InlineData(30)] // Another amount
    [InlineData(null)]
    public async Task RefundThatCannotBeFound_IsLeftForStaff(int? amount)
    {
        await ReportRefundAsync(RefundTransactionIds.MakeUp("evt_1"), 40m);

        (await FailAsync("re_1", amount)).Success.ShouldBeTrue();

        (await GetNetPaymentAsync()).ShouldBe(60m);
        (await GetNotesAsync()).ShouldContain(n => n.StartsWith("A refund that could not be matched to one on this order failed at card (re_1)"));
    }

    [Fact]
    public async Task TwoRefundsWithoutAnId_OfTheSameAmount_AreLeftForStaff()
    {
        await ReportRefundAsync(RefundTransactionIds.MakeUp("evt_1"), 40m);
        await ReportRefundAsync(RefundTransactionIds.MakeUp("evt_2"), 40m);

        await FailAsync("re_1", 40m);

        (await GetNetPaymentAsync()).ShouldBe(20m);
        (await GetNotesAsync()).ShouldContain(n => n.Contains("more than one refund of this order can be meant"));
        (await GetQuestionsAsync()).Count.ShouldBe(2);
    }

    /// <summary>Nothing went back, so nothing keeps staff from refunding again.</summary>
    [Fact]
    public async Task RefundWithoutAClearAnswer_ThatFailed_IsNotOpenAnyMore()
    {
        _gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        (await RefundAsync(40m, "first")).IsOutcomeUnknown.ShouldBeTrue();
        (await RefundAsync(40m, "second")).Success.ShouldBeFalse();

        await FailAsync("re_1", 40m);

        var again = await RefundAsync(40m, "third");
        again.Success.ShouldBeTrue(again.Messages.FirstOrDefault()?.Message);
        (await GetNetPaymentAsync()).ShouldBe(60m);
        _harness.Published.Published.OfType<PaymentRefundFailedNotification>().ShouldBeEmpty();
    }

    /// <summary>The gateway can be faster than the request that made the refund. The event has to come again.</summary>
    [Fact]
    public async Task FailureBeforeTheRefundIsOnRecord_IsAskedForAgain()
    {
        CrudResult<Payment?>? early = null;
        var reference = "";
        _gateway.OnRefund = () =>
        {
            reference = _gateway.ReferenceOf("first");
            early = OtherServer.RunAsync(() => _harness.Payments.RecordWebhookRefundFailureAsync(Failure(reference, 40m)))
                .WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        };

        (await RefundAsync(40m, "first")).Success.ShouldBeTrue();
        early.ShouldNotBeNull().Success.ShouldBeFalse();
        (await FailAsync(reference, 40m)).Success.ShouldBeTrue();

        (await GetNetPaymentAsync()).ShouldBe(100m);
    }

    /// <summary>One refund can be several at the gateway, for example at Nets Easy for a payment with two captures.</summary>
    [Fact]
    public async Task PartOfARefund_ThatFailed_CanBeRefundedAgain()
    {
        await ReportRefundAsync("re_1,re_2", 40m);

        await FailAsync("re_2", 15m);
        await FailAsync("re_2", 15m);

        (await GetNetPaymentAsync()).ShouldBe(75m);
        _harness.Published.Published.OfType<PaymentRefundFailedNotification>().ShouldHaveSingleItem().RefundAmount.ShouldBe(15m);
        (await GetQuestionsAsync()).ShouldBeEmpty();
        (await RefundAsync(75m, "again")).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(25, 15)]
    [InlineData(null, null)]
    [InlineData(null, 15)]
    [InlineData(25, null)]
    public async Task EveryPartOfARefund_ThatFailed_LeavesNothingRefunded(int? first, int? second)
    {
        await ReportRefundAsync("re_1,re_2", 40m);

        await FailAsync("re_1", first);
        await FailAsync("re_2", second);
        await FailAsync("re_1", first);

        (await GetNetPaymentAsync()).ShouldBe(100m);
        (await GetQuestionsAsync()).ShouldBeEmpty();
        _harness.Published.Published.OfType<PaymentRefundFailedNotification>().Sum(n => n.RefundAmount).ShouldBe(40m);
    }

    /// <summary>Nobody knows how much of it the customer got, so staff answer.</summary>
    [Fact]
    public async Task PartOfARefund_ThatFailedWithoutAnAmount_IsAskedToStaff()
    {
        await ReportRefundAsync("re_1,re_2", 40m);

        await FailAsync("re_1");

        (await GetNetPaymentAsync()).ShouldBe(60m);
        (await GetQuestionsAsync()).ShouldHaveSingleItem().Amount.ShouldBe(40m);
        (await RefundAsync(10m, "next")).Success.ShouldBeFalse();
    }

    /// <summary>
    /// Some gateways send an event for a refund that they refused at once. It can come after a second try whose answer was
    /// lost although the money went.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventOfARefusedRefund_DoesNotOpenTheWayForAThird(bool isRecordedByStaff)
    {
        _gateway.Answers.Enqueue(FakeRefundAnswer.Refused);
        _gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(40m, "first");
        await RefundAsync(40m, "second");
        if (isRecordedByStaff)
        {
            await AnswerAsync(UnconfirmedRefundAction.RecordAsRefunded);
        }

        await FailAsync("pay_1:5", 40m);
        await FailAsync("pay_1:5", 40m);

        (await RefundAsync(40m, "third")).Success.ShouldBeFalse();
        _gateway.TotalRefunded.ShouldBe(40m);
        (await GetQuestionsAsync()).ShouldHaveSingleItem().Amount.ShouldBe(40m);
        (await GetNotesAsync()).Count(n => n.Contains("pay_1:5")).ShouldBe(1);

        // Staff have seen the second refund at the gateway. The same event asks them no more.
        await AnswerAsync(UnconfirmedRefundAction.RecordAsRefunded);
        await FailAsync("pay_1:5", 40m);

        (await GetQuestionsAsync()).ShouldBeEmpty();
        (await GetNetPaymentAsync()).ShouldBe(60m);
        await ReportRefundAsync(_gateway.ReferenceOf("second"), 40m);
        (await GetNetPaymentAsync()).ShouldBe(60m);
    }

    /// <summary>The event came before the second try, so it can only be about the first.</summary>
    [Fact]
    public async Task EventOfARefusedRefund_BeforeTheNextTry_LeavesNoDoubt()
    {
        _gateway.Answers.Enqueue(FakeRefundAnswer.Refused);
        _gateway.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        await RefundAsync(40m, "first");
        await FailAsync("re_1", 40m);
        await RefundAsync(40m, "second");

        await FailAsync("re_1", 40m);
        (await GetQuestionsAsync()).ShouldHaveSingleItem();
        await FailAsync("re_2", 40m);

        (await GetQuestionsAsync()).ShouldBeEmpty();
        (await RefundAsync(40m, "third")).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(UnconfirmedRefundAction.RecordAsRefunded, 60, 0)]
    [InlineData(UnconfirmedRefundAction.TreatAsNotRefunded, 100, 1)]
    public async Task RefundThatEndedUnclear_CountsUntilStaffAnswer(UnconfirmedRefundAction answer, int expected, int failures)
    {
        await RefundAsync(40m, "first");
        var reference = _gateway.ReferenceOf("first");

        await FailAsync(reference, 40m, isOutcomeUnknown: true);
        await FailAsync(reference, 40m, isOutcomeUnknown: true);

        (await GetNetPaymentAsync()).ShouldBe(60m);
        (await RefundAsync(10m, "next")).Success.ShouldBeFalse();
        var question = (await GetQuestionsAsync()).ShouldHaveSingleItem();
        question.CanSendAgain.ShouldBeFalse();
        (await GetNotesAsync()).Count(n => n.Contains("not certain that the customer got the money")).ShouldBe(1);
        (await Unconfirmed.GetPaymentsToAnswerAsync(_invoice.Id)).ShouldBe([_payment.Id]);

        await AnswerAsync(answer);
        await FailAsync(reference, 40m, isOutcomeUnknown: true);

        (await GetNetPaymentAsync()).ShouldBe(expected);
        (await GetQuestionsAsync()).ShouldBeEmpty();
        _harness.Published.Published.OfType<PaymentRefundFailedNotification>().Count().ShouldBe(failures);
        (await RefundAsync(10m, "next")).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 60)]
    public async Task RefundThatEndedUnclear_IsAnsweredByTheGateway(bool hasFailed, int expected)
    {
        await RefundAsync(40m, "first");
        var reference = _gateway.ReferenceOf("first");
        await FailAsync(reference, 40m, isOutcomeUnknown: true);

        await (hasFailed ? FailAsync(reference, 40m) : ReportRefundAsync(reference, 40m));

        (await GetNetPaymentAsync()).ShouldBe(expected);
        (await GetQuestionsAsync()).ShouldBeEmpty();
    }

    /// <summary>The same request again must say what the customer has: nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameRequest_AfterTheRefundFailed_SaysSo(bool isRecordedByHand)
    {
        await RefundAsync(40m, "first");
        await FailAsync(_gateway.ReferenceOf("first"));

        var again = isRecordedByHand
            ? await _harness.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = _payment.Id, Amount = 40m, Reason = "Damaged", IdempotencyKey = "first" })
            : await RefundAsync(40m, "first");

        again.Success.ShouldBeFalse();
        again.ResultObject.ShouldBeNull();
        again.Messages.ShouldHaveSingleItem().Message!.ShouldContain("has failed");
        _gateway.Requests.Count.ShouldBe(1);
        (await RefundAsync(40m, "new")).Success.ShouldBeTrue();
        (await GetNetPaymentAsync()).ShouldBe(60m);
    }

    /// <summary>Buckaroo calls 490 "final in most cases", so 190 can follow for the same refund.</summary>
    [Fact]
    public async Task RefundThatSucceedsAfterItFailed_CountsAgain_AndStaffHearIt()
    {
        await RefundAsync(40m, "first");
        var reference = _gateway.ReferenceOf("first");
        await FailAsync(reference, 40m);

        await ReportRefundAsync(reference, 40m);
        await ReportRefundAsync(reference, 40m);

        (await GetNetPaymentAsync()).ShouldBe(60m);
        (await GetNotesAsync()).Where(n => n.Contains("was made after all")).ShouldHaveSingleItem().ShouldContain("can be an older message");
        _harness.Published.Published.OfType<PaymentRefundedNotification>().Count().ShouldBe(2);
    }

    /// <summary>An old event of the gateway comes a second time, after the refund has failed.</summary>
    [Fact]
    public async Task RepeatedSuccessEvent_DoesNotUndoTheFailure()
    {
        await RefundAsync(40m, "first");
        var reference = _gateway.ReferenceOf("first");
        await ReportRefundAsync(reference, 40m);
        await FailAsync(reference, 40m);

        await ReportRefundAsync(reference, 40m);

        (await GetNetPaymentAsync()).ShouldBe(100m);
    }

    private static RecordWebhookRefundFailureParameters Failure(string refundTransactionId, decimal? amount, bool isOutcomeUnknown = false) => new()
    {
        ProviderAlias = "card",
        RefundTransactionId = refundTransactionId,
        OriginalTransactionId = "pay_1",
        Amount = amount,
        IsOutcomeUnknown = isOutcomeUnknown,
        Reason = "account closed"
    };

    private async Task<CrudResult<Payment?>> FailAsync(string refundTransactionId, decimal? amount = null, bool isOutcomeUnknown = false)
    {
        var result = await _harness.Payments.RecordWebhookRefundFailureAsync(Failure(refundTransactionId, amount, isOutcomeUnknown));
        fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private IUnconfirmedRefundService Unconfirmed =>
        ActivatorUtilities.CreateInstance<UnconfirmedRefundService>(fixture.ServiceProvider, _harness.Payments, _harness.Published);

    private async Task<List<UnconfirmedRefundDto>> GetQuestionsAsync() =>
        (await _harness.Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = _payment.Id })).ResultObject!.UnconfirmedRefunds;

    private async Task AnswerAsync(UnconfirmedRefundAction action)
    {
        var question = (await GetQuestionsAsync()).ShouldHaveSingleItem();
        var result = await Unconfirmed.ResolveAsync(new ResolveUnconfirmedRefundParameters
        {
            PaymentId = question.PaymentId,
            RefundId = question.Id,
            Action = action
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<PaymentRefundResult> RefundAsync(decimal amount, string key) =>
        (await _harness.Payments.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = _payment.Id,
            Amount = amount,
            Reason = "Damaged",
            IdempotencyKey = key
        })).ShouldBeAssignableTo<PaymentRefundResult>()!;

    private async Task ReportRefundAsync(string refundTransactionId, decimal amount)
    {
        (await _harness.Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = refundTransactionId,
            OriginalTransactionId = "pay_1",
            Amount = amount,
            CurrencyCode = "GBP",
            WebhookEventId = $"evt_{refundTransactionId}"
        })).Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<decimal> GetNetPaymentAsync() =>
        (await _harness.LoadAsync(_invoice)).Payments!.Where(p => p.PaymentSuccess).Sum(p => p.Amount);

    private async Task<List<string>> GetNotesAsync() =>
        (await _harness.LoadAsync(_invoice)).Notes.Select(n => n.Description ?? string.Empty).ToList();
}
