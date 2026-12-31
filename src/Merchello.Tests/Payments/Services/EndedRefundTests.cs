using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// A refund that failed is over, an event never decides by amount alone, and one refund is paid once.
/// </summary>
[Collection("Integration Tests")]
public class EndedRefundTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public EndedRefundTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IPaymentService Payments => _fixture.GetService<IPaymentService>();

    /// <summary>
    /// Stripe, Mollie and PayPal give the first answer again for the same key. The answer was lost, the gateway then said
    /// that this refund failed, and the same request comes again: the old "accepted" must not be recorded.
    /// </summary>
    [Fact]
    public async Task SameRequest_AfterTheUnclearRefundFailed_IsNotRecordedAsRefunded()
    {
        var (gateway, payment) = await PayAsync(gatewayRecognisesKeys: true);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        (await RefundAsync(payment, 40m, "a")).IsOutcomeUnknown.ShouldBeTrue();
        await ReportFailureAsync(payment, gateway.ReferenceOf("a"), 40m);

        var again = await RefundAsync(payment, 40m, "a");

        again.Success.ShouldBeFalse("a refund that failed was recorded as made");
        (await RefundableAsync(payment)).ShouldBe(100m);
    }

    /// <summary>The same on a return, where staff process the refund again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Return_ProcessedAgain_AfterItsUnclearRefundFailed_IsNotRecordedAsRefunded(bool isSentAgain)
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();
        var failed = gateway.ReferenceOf(gateway.Requests.Single().IdempotencyKey!);
        await ReportFailureAsync(scenario.Payments.Single(), failed, 50m);

        var again = isSentAgain ? await scenario.DecideAsync(UnconfirmedRefundAction.SendAgain) : await scenario.RefundAsync();

        (await scenario.LoadRefundsAsync()).ShouldNotContain(
            r => r.PaymentSuccess && r.TransactionId == failed,
            $"return is {(await scenario.LoadAsync()).Status}; {again.Messages.FirstOrDefault()?.Message}");
    }

    /// <summary>Control: when staff state on the return that it was not made, a new refund goes out.</summary>
    [Fact]
    public async Task Return_AnsweredNotMade_AfterItsUnclearRefundFailed_RefundsAnew()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();
        await ReportFailureAsync(scenario.Payments.Single(), gateway.ReferenceOf(gateway.Requests.Single().IdempotencyKey!), 50m);

        var result = await scenario.DecideAsync(UnconfirmedRefundAction.TreatAsNotRefunded);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        gateway.RefundCount.ShouldBe(2);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
    }

    /// <summary>
    /// The first refund failed at the gateway and staff answered so. The second was paid, and its answer was lost. Then both
    /// events of the first arrive: "made", which takes the place of the second because the amount is the same, and "failed",
    /// which then frees the money of the second.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateEventsOfAnEarlierRefund_DoNotFreeTheMoneyOfTheNext(bool isRecordedByStaff)
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "a");
        (await AnswerAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, null)).ShouldBeTrue();
        await RefundAsync(payment, 40m, "b");
        if (isRecordedByStaff)
        {
            (await AnswerAsync(payment, UnconfirmedRefundAction.RecordAsRefunded, null)).ShouldBeTrue();
        }

        await ReportSuccessAsync(payment, gateway.ReferenceOf("a"), 40m);
        await ReportFailureAsync(payment, gateway.ReferenceOf("a"), 40m);

        (await RefundableAsync(payment)).ShouldBeLessThanOrEqualTo(60m, "the 40 of the second refund are gone");
    }

    /// <summary>
    /// The same request on two servers. The other one makes and records the refund after this one looked for the key and
    /// before it saves its attempt.
    /// </summary>
    [Fact]
    public async Task SameKeyOnTwoServers_IsPaidOnce()
    {
        var (gateway, payment) = await PayAsync();
        var isDone = false;
        var publisher = new BeforeRefundPublisher(_fixture.GetService<IMerchelloNotificationPublisher>(), async () =>
        {
            if (!isDone)
            {
                isDone = true;
                (await OtherServer.RunAsync(async () =>
                {
                    using var scope = _fixture.CreateScope();
                    return (await scope.ServiceProvider.GetRequiredService<IPaymentService>().ProcessRefundAsync(Request())).Success;
                }).WaitAsync(TimeSpan.FromSeconds(60))).ShouldBeTrue();
            }
        });
        var service = ActivatorUtilities.CreateInstance<PaymentService>(_fixture.ServiceProvider, publisher);

        await service.ProcessRefundAsync(Request());

        isDone.ShouldBeTrue();
        gateway.TotalRefunded.ShouldBe(40m, $"refundable is {await RefundableAsync(payment)}");

        ProcessRefundParameters Request() => new() { PaymentId = payment.Id, Amount = 40m, Reason = "Damaged", IdempotencyKey = "a" };
    }

    /// <summary>
    /// Failed, made after all, and then the first event comes once more on another server. Counting it as failed again
    /// without a word lets staff refund the same money twice.
    /// </summary>
    [Fact]
    public async Task FailureEventRepeated_AfterTheRefundSucceeded_IsNotSilent()
    {
        var (gateway, payment) = await PayAsync();
        await RefundAsync(payment, 40m, "a");
        var reference = gateway.ReferenceOf("a");
        await ReportFailureAsync(payment, reference, 40m);
        await ReportSuccessAsync(payment, reference, 40m);
        (await RefundableAsync(payment)).ShouldBe(60m);
        var notes = (await NotesAsync(payment)).Count;

        await ReportFailureAsync(payment, reference, 40m);

        var refundable = await RefundableAsync(payment);
        (refundable == 60m || (await NotesAsync(payment)).Count > notes).ShouldBeTrue($"refundable is {refundable} and no note says why");
    }

    /// <summary>Staff refunded again before the gateway changed its mind.</summary>
    [Fact]
    public async Task SuccessAfterFailure_WhenStaffRefundedAgain_IsCountedAndToldToStaff()
    {
        var (gateway, payment) = await PayAsync();
        await RefundAsync(payment, 100m, "a");
        await ReportFailureAsync(payment, gateway.ReferenceOf("a"), 100m);
        (await RefundAsync(payment, 100m, "b")).Success.ShouldBeTrue();

        await ReportSuccessAsync(payment, gateway.ReferenceOf("a"), 100m);

        (await NotesAsync(payment)).ShouldContain(n => n.Contains("was made after all"));
        (await Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject.ShouldNotBeNull().RefundableAmount.ShouldBe(0m);
        (await RefundAsync(payment, 10m, "c")).Success.ShouldBeFalse();
    }

    /// <summary>A return over two payments: the first refund fails while the second still waits for an answer.</summary>
    [Fact]
    public async Task Return_OverTwoPayments_CanBeFinished_WhenOnePartFailsLater()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        gateway.Answers.Enqueue(FakeRefundAnswer.Success);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 60m), ("card", 40m)]);
        await scenario.RefundAsync();
        var first = gateway.Requests[0];
        await ReportFailureAsync(scenario.Payments.Single(p => p.Id == first.PaymentId), gateway.ReferenceOf(first.IdempotencyKey!), first.Amount!.Value);

        var result = await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded, number: 2);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
        (await scenario.LoadRefundsAsync()).Where(r => r.PaymentSuccess).Sum(r => -r.Amount).ShouldBe(100m);
    }

    /// <summary>The limit was set after the refund was started, and the other way round.</summary>
    [Theory]
    [InlineData("unlimited", "cap:50|invoice", false)]
    [InlineData("cap:50|invoice", "unlimited", true)]
    public async Task RefundLimit_ThatChangedLater_IsTheOneThatCounts(string before, string after, bool isAllowed)
    {
        var started = RefundLimitedUser.Create(Cap(before));
        var answers = RefundLimitedUser.Create(Cap(after));
        Mock.Get(answers).SetupGet(u => u.Key).Returns(started.Key);
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "a", started);

        (await AnswerAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, answers)).ShouldBe(isAllowed);

        static string Cap(string cap) => cap == "unlimited" ? Core.Authorization.Models.MerchelloRefundCapGranularPermission.UnlimitedToken : cap;
    }

    /// <summary>A colleague was wrong, and the gateway reports the refund: it counts once towards the limit, not twice.</summary>
    [Fact]
    public async Task RefundLimit_CountsARefundOnce_WhenItWasMadeAfterAll()
    {
        var user = RefundLimitedUser.Create("cap:50|invoice");
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "a", user);
        (await AnswerAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded, RefundLimitedUser.Create("cap:50|invoice"))).ShouldBeTrue();
        await ReportSuccessAsync(payment, gateway.ReferenceOf("a"), 40m);

        (await RefundableAsync(payment)).ShouldBe(60m);
        (await RefundAsync(payment, 11m, "b", user)).Success.ShouldBeFalse();
        (await RefundAsync(payment, 10m, "c", user)).Success.ShouldBeTrue();
    }

    /// <summary>The database remembers which events it had, so a true repeat changes nothing, on any server.</summary>
    [Fact]
    public async Task RepeatedFailureEvent_ChangesNothing_AndANewOneIsTold()
    {
        var (gateway, payment) = await PayAsync();
        await RefundAsync(payment, 40m, "a");
        var reference = gateway.ReferenceOf("a");
        await ReportFailureAsync(payment, reference, 40m, "evt_failed_1");
        await ReportSuccessAsync(payment, reference, 40m);
        var notes = (await NotesAsync(payment)).Count;

        await ReportFailureAsync(payment, reference, 40m, "evt_failed_1");
        await ReportSuccessAsync(payment, reference, 40m);
        (await RefundableAsync(payment)).ShouldBe(60m);
        (await NotesAsync(payment)).Count.ShouldBe(notes);

        await ReportFailureAsync(payment, reference, 40m, "evt_failed_2");
        (await RefundableAsync(payment)).ShouldBe(100m);
        (await NotesAsync(payment)).Count.ShouldBe(notes + 1);

        // Older news once more
        await ReportFailureAsync(payment, reference, 40m, "evt_failed_1");
        await ReportSuccessAsync(payment, reference, 40m);
        (await RefundableAsync(payment)).ShouldBe(100m);
        (await NotesAsync(payment)).Count.ShouldBe(notes + 1);
    }

    /// <summary>The refund never got on record here, for example because it was made at the gateway.</summary>
    [Fact]
    public async Task SuccessAfterFailure_OfARefundThatIsNotOnRecord_IsToldToStaff()
    {
        var (_, payment) = await PayAsync();
        await ReportFailureAsync(payment, "re_elsewhere", 40m);

        await ReportSuccessAsync(payment, "re_elsewhere", 40m);

        (await RefundableAsync(payment)).ShouldBe(60m);
        (await NotesAsync(payment)).ShouldContain(n => n.Contains("was made after all"));
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(40, true)]
    public async Task SameKey_ForAnotherRefund_IsRefusedBeforeItIsSent(int amount, bool isOtherPayment)
    {
        var (gateway, payment) = await PayAsync();
        var other = isOtherPayment ? (await PayAsync()).Payment : payment;
        (await RefundAsync(payment, 40m, "a")).Success.ShouldBeTrue();
        gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: false);

        (await RefundAsync(other, amount, "a")).Success.ShouldBeFalse();

        gateway.Requests.ShouldBeEmpty();
        (await RefundAsync(other, amount, "b")).Success.ShouldBeTrue("the order may not be blocked");
    }

    /// <summary>
    /// Two orders with the same key at the same moment: neither server can see the other in time. Both were paid, so both
    /// have to be on record.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameKey_OnTwoOrdersAtOnce_PutsBothOnRecord(bool isAnswerLost)
    {
        var (gateway, payment) = await PayAsync();
        var other = (await PayAsync()).Payment;
        gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: false);
        if (isAnswerLost)
        {
            gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        }

        gateway.OnRefund = () =>
        {
            gateway.OnRefund = null;
            using var db = _fixture.CreateDbContext();
            db.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = other.InvoiceId,
                ParentPaymentId = other.Id,
                Amount = -40m,
                CurrencyCode = other.CurrencyCode,
                PaymentProviderAlias = "card",
                PaymentMethod = "card",
                PaymentType = PaymentType.PartialRefund,
                PaymentSuccess = true,
                TransactionId = "re_other",
                IdempotencyKey = "a",
                DateCreated = DateTime.UtcNow
            });
            db.SaveChanges();
        };

        var result = await RefundAsync(payment, 40m, "a");

        result.IsOutcomeUnknown.ShouldBe(isAnswerLost);
        if (isAnswerLost)
        {
            (await AnswerAsync(payment, UnconfirmedRefundAction.RecordAsRefunded, null)).ShouldBeTrue();
        }

        (await RefundableAsync(payment)).ShouldBe(60m);
        (await RefundableAsync(other)).ShouldBe(60m);
        (await Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject!.UnconfirmedRefunds.ShouldBeEmpty();
        (await RefundAsync(payment, 10m, "next")).Success.ShouldBeTrue();
    }

    /// <summary>The gateway has paid and the database refuses the refund: nobody may think that nothing went out.</summary>
    [Fact]
    public async Task RefundThatWasPaid_AndCannotBeSaved_CountsAndIsAskedToStaff()
    {
        var (gateway, payment) = await PayAsync();
        var service = ActivatorUtilities.CreateInstance<PaymentService>(
            _fixture.ServiceProvider,
            _fixture.CreateScopeProvider(new UnsavableRefundInterceptor()));

        var result = (await service.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 40m,
            Reason = "Damaged",
            IdempotencyKey = "a"
        })).ShouldBeAssignableTo<PaymentRefundResult>()!;

        result.Success.ShouldBeFalse();
        result.IsOutcomeUnknown.ShouldBeTrue();
        gateway.TotalRefunded.ShouldBe(40m);
        (await RefundableAsync(payment)).ShouldBe(60m);
        (await RefundAsync(payment, 40m, "b")).Success.ShouldBeFalse();
        (await AnswerAsync(payment, UnconfirmedRefundAction.RecordAsRefunded, null)).ShouldBeTrue();
        (await RefundableAsync(payment)).ShouldBe(60m);
        gateway.TotalRefunded.ShouldBe(40m);
    }

    private async Task<(FakeRefundGateway Gateway, Payment Payment)> PayAsync(bool gatewayRecognisesKeys = false)
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: gatewayRecognisesKeys);
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        invoice.StoreCurrencyCode = invoice.CurrencyCode;
        var payment = data.CreatePayment(invoice, 100m, currencyCode: invoice.CurrencyCode);
        payment.PaymentProviderAlias = "card";
        payment.TransactionId = $"card_{Guid.NewGuid():N}";
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (gateway, payment);
    }

    private async Task<PaymentRefundResult> RefundAsync(Payment payment, decimal amount, string key, IUser? user = null) =>
        (await Payments.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = amount,
            Reason = "Damaged",
            IdempotencyKey = key,
            AuthorizingUser = user
        })).ShouldBeAssignableTo<PaymentRefundResult>()!;

    private async Task ReportFailureAsync(Payment payment, string reference, decimal amount, string? eventId = null) =>
        (await Payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = reference,
            OriginalTransactionId = payment.TransactionId,
            Amount = amount,
            Reason = "Rejected by acquirer",
            WebhookEventId = eventId
        })).Success.ShouldBeTrue();

    private Task ReportSuccessAsync(Payment payment, string reference, decimal amount) =>
        Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "card",
            OriginalTransactionId = payment.TransactionId,
            RefundTransactionId = reference,
            Amount = amount,
            CurrencyCode = payment.CurrencyCode,
            WebhookEventId = $"evt_success_{reference}"
        });

    private async Task<decimal> RefundableAsync(Payment payment) =>
        (await Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject!.RefundableAmount;

    private async Task<List<string>> NotesAsync(Payment payment)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == payment.InvoiceId)).Notes.Select(n => n.Description ?? "").ToList();
    }

    private async Task<bool> AnswerAsync(Payment payment, UnconfirmedRefundAction action, IUser? user)
    {
        var refund = (await Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject!.UnconfirmedRefunds.Single();
        return (await _fixture.GetService<IUnconfirmedRefundService>().ResolveAsync(new ResolveUnconfirmedRefundParameters
        {
            PaymentId = refund.PaymentId,
            RefundId = refund.Id,
            Action = action,
            AuthorizingUser = user
        })).Success;
    }
}
