using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Payments.Services;
using Merchello.Core.Returns.Models;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// The gateway's events about refunds, repeated, late, without IDs or on two servers: they count once, and staff are told once.
/// </summary>
[Collection("Integration Tests")]
public class RefundEventTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public RefundEventTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IPaymentService Payments => _fixture.GetService<IPaymentService>();

    /// <summary>A gateway without event IDs repeats what it said last. Only a real change may say something.</summary>
    [Fact]
    public async Task EventsWithoutIds_Repeated_AddNoNotes()
    {
        var (gateway, payment) = await PayAsync();
        await RefundAsync(payment, 40m, "a");
        var reference = gateway.ReferenceOf("a");
        await ReportFailureAsync(payment, reference, 40m);
        var afterFailure = (await NotesAsync(payment)).Count;
        await ReportFailureAsync(payment, reference, 40m);
        await ReportFailureAsync(payment, reference, 40m);
        (await NotesAsync(payment)).Count.ShouldBe(afterFailure);
        (await RefundableAsync(payment)).ShouldBe(100m);

        await ReportSuccessAsync(payment, reference, 40m, hasEventId: false);
        var afterSuccess = (await NotesAsync(payment)).Count;
        await ReportSuccessAsync(payment, reference, 40m, hasEventId: false);
        (await NotesAsync(payment)).Count.ShouldBe(afterSuccess);
        (await RefundableAsync(payment)).ShouldBe(60m);

        await ReportFailureAsync(payment, reference, 40m);
        (await RefundableAsync(payment)).ShouldBe(100m);
        (await NotesAsync(payment)).Count.ShouldBeGreaterThan(afterSuccess);
    }

    /// <summary>The same for a refund that could not be matched, or that was asked to staff.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnmatchedEvents_Repeated_AskOnce(bool hasEventIds)
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "a");
        (await AnswerAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded)).ShouldBeTrue();
        await RefundAsync(payment, 40m, "b");

        await ReportSuccessAsync(payment, gateway.ReferenceOf("b"), 40m, hasEventIds);
        var notes = (await NotesAsync(payment)).Count;
        await ReportSuccessAsync(payment, gateway.ReferenceOf("b"), 40m, hasEventIds);
        (await NotesAsync(payment)).Count.ShouldBe(notes);
        (await AnswerAsync(payment, UnconfirmedRefundAction.RecordAsRefunded)).ShouldBeTrue();
        notes = (await NotesAsync(payment)).Count;
        await ReportSuccessAsync(payment, gateway.ReferenceOf("b"), 40m, hasEventIds);

        (await NotesAsync(payment)).Count.ShouldBe(notes);
        (await RefundableAsync(payment)).ShouldBe(60m);
        (await RefundAsync(payment, 60m, "c")).Success.ShouldBeTrue();
    }

    /// <summary>Refused again and again: staff, with a new key each time, and a return can always go on.</summary>
    [Fact]
    public async Task RefusedRefunds_NeverBlockTheNextOne()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card");
        for (var i = 0; i < 4; i++)
        {
            gateway.Answers.Enqueue(FakeRefundAnswer.Refused);
        }

        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 100m)]);
        await scenario.RefundAsync();
        await scenario.RefundAsync();
        (await RefundAsync(scenario.Payments.Single(), 50m, "a")).IsOutcomeUnknown.ShouldBeFalse();
        (await RefundAsync(scenario.Payments.Single(), 50m, "a")).Success.ShouldBeFalse();
        (await RefundAsync(scenario.Payments.Single(), 50m, "b")).Success.ShouldBeFalse();
        gateway.Requests.Count.ShouldBe(4);

        (await RefundAsync(scenario.Payments.Single(), 50m, "c")).Success.ShouldBeTrue();
        var result = await scenario.RefundAsync();
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        gateway.TotalRefunded.ShouldBeLessThanOrEqualTo(100m);
    }

    /// <summary>Two payments of the same amount on one order: an event about one says nothing about the other.</summary>
    [Fact]
    public async Task EventOfOnePayment_LeavesTheOtherAlone()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: false);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 50m), ("card", 50m)]);
        var (first, second) = (scenario.Payments[0], scenario.Payments[1]);
        await RefundAsync(first, 20m, "a");

        await ReportSuccessAsync(second, "re_dashboard", 20m);
        (await RefundableAsync(first)).ShouldBe(30m);
        (await RefundableAsync(second)).ShouldBe(30m);
        await ReportFailureAsync(second, "re_dashboard", 20m, "evt_1");

        (await RefundableAsync(first)).ShouldBe(30m);
        (await RefundableAsync(second)).ShouldBe(50m);
    }

    /// <summary>The same event on two servers at the same moment.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameEventOnTwoServers_CountsOnce(bool hasEventIds)
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "a");
        var reference = gateway.ReferenceOf("a");

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => OtherServer.RunAsync(async () =>
        {
            using var scope = _fixture.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordWebhookRefundAsync(new RecordWebhookRefundParameters
            {
                ProviderAlias = "card",
                OriginalTransactionId = payment.TransactionId,
                RefundTransactionId = reference,
                Amount = 40m,
                CurrencyCode = payment.CurrencyCode,
                WebhookEventId = hasEventIds ? "evt_1" : null
            });
        })));

        (await RefundableAsync(payment)).ShouldBe(60m);
        await ReportFailureAsync(payment, reference, 40m);
        (await RefundableAsync(payment)).ShouldBe(100m);
    }

    /// <summary>
    /// Staff recorded a lost refund, the gateway reports it as failed or unclear and staff are asked. Then it reports it as made, or
    /// that older event comes late. Staff must be told, and still have to answer when it had failed.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)] // Without a second refund a failure needs no question
    public async Task MadeEventThatClosesAQuestion_IsTold(bool isUnclear, bool hasRefusedRefund)
    {
        var (gateway, payment) = await PayAsync();
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment, 40m, "a");
        (await AnswerAsync(payment, UnconfirmedRefundAction.RecordAsRefunded)).ShouldBeTrue();
        if (hasRefusedRefund)
        {
            gateway.Answers.Enqueue(FakeRefundAnswer.Refused);
            await RefundAsync(payment, 40m, "b");
        }

        using (var scope = _fixture.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
            {
                ProviderAlias = "card",
                OriginalTransactionId = payment.TransactionId,
                RefundTransactionId = gateway.ReferenceOf("a"),
                Amount = 40m,
                IsOutcomeUnknown = isUnclear,
                WebhookEventId = "evt_failed",
                Reason = "Account closed"
            });
        }

        var before = await NotesAsync(payment);
        await ReportSuccessAsync(payment, gateway.ReferenceOf("a"), 40m);
        var after = await NotesAsync(payment);

        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == payment.InvoiceId);
        var isStillAsked = RefundAttempts.GetUnanswered(invoice).Count > 0;
        after.Count.ShouldBe(before.Count + 1, string.Join("\n", after));

        // After a failure this can be an older event that comes late, so the refund must not count as made for good
        isStillAsked.ShouldBe(!isUnclear);
        (await RefundableAsync(payment)).ShouldBe(60m);

        await ReportSuccessAsync(payment, gateway.ReferenceOf("a"), 40m, hasEventId: false);
        (await NotesAsync(payment)).Count.ShouldBe(after.Count);
        if (isStillAsked)
        {
            (await AnswerAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded)).ShouldBeTrue();
            (await RefundableAsync(payment)).ShouldBe(100m);
        }
    }

    /// <summary>Two answers "not made" of the same amount, and the gateway says that one was made: staff must hear it.</summary>
    [Fact]
    public async Task MadeAfterTwoAnswersNotMade_CountsAndIsTold()
    {
        var (gateway, payment) = await PayAsync();
        foreach (var key in new[] { "a", "b" })
        {
            gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
            await RefundAsync(payment, 40m, key);
            (await AnswerAsync(payment, UnconfirmedRefundAction.TreatAsNotRefunded)).ShouldBeTrue();
        }

        await ReportSuccessAsync(payment, gateway.ReferenceOf("a"), 40m);

        (await RefundableAsync(payment)).ShouldBe(60m);
        (await NotesAsync(payment)).Count(n => n.Contains("was made after all")).ShouldBe(1);
        await ReportSuccessAsync(payment, gateway.ReferenceOf("a"), 40m, hasEventId: false);
        (await NotesAsync(payment)).Count(n => n.Contains("was made after all")).ShouldBe(1);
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

    private async Task<PaymentRefundResult> RefundAsync(Payment payment, decimal amount, string key) =>
        (await Payments.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = amount,
            Reason = "Damaged",
            IdempotencyKey = key
        })).ShouldBeAssignableTo<PaymentRefundResult>()!;

    private async Task ReportFailureAsync(Payment payment, string reference, decimal amount, string? eventId = null) =>
        (await Payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = reference,
            OriginalTransactionId = payment.TransactionId,
            Amount = amount,
            WebhookEventId = eventId,
            Reason = "Rejected by acquirer"
        })).Success.ShouldBeTrue();

    private Task ReportSuccessAsync(Payment payment, string reference, decimal amount, bool hasEventId = true) =>
        Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "card",
            OriginalTransactionId = payment.TransactionId,
            RefundTransactionId = reference,
            Amount = amount,
            CurrencyCode = payment.CurrencyCode,
            WebhookEventId = hasEventId ? $"evt_success_{reference}" : null
        });

    private async Task<decimal> RefundableAsync(Payment payment) =>
        (await Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject!.RefundableAmount;

    private async Task<List<string>> NotesAsync(Payment payment)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == payment.InvoiceId)).Notes.Select(n => n.Description ?? "").ToList();
    }

    private async Task<bool> AnswerAsync(Payment payment, UnconfirmedRefundAction action)
    {
        var refund = (await Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject!.UnconfirmedRefunds.Single();
        return (await _fixture.GetService<IUnconfirmedRefundService>().ResolveAsync(new ResolveUnconfirmedRefundParameters
        {
            PaymentId = refund.PaymentId,
            RefundId = refund.Id,
            Action = action
        })).Success;
    }
}
