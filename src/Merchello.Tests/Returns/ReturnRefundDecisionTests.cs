using System.Text.Json;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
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
/// What staff say about a refund counts only for that refund, and a refund is sent again only as exactly the same request.
/// </summary>
[Collection("Integration Tests")]
public class ReturnRefundDecisionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnRefundDecisionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsRefunded_ForARefundAColleagueAlreadyMarkedAsNotMade_IsRefusedAndAsksForAReload(bool secondWasMade)
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        card.Answers.Enqueue(secondWasMade ? FakeRefundAnswer.LostAfterRefund : FakeRefundAnswer.LostBeforeRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 100m)]);
        await scenario.RefundAsync(50m);
        await scenario.DecideAsync(UnconfirmedRefundAction.TreatAsNotRefunded);
        var sent = card.Requests.Count;

        // The window of the other staff member still shows refund 1 as unconfirmed
        var result = await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded);

        result.Success.ShouldBeFalse();
        result.Messages.First().Message!.ShouldContain("Check the refunds of the return again");
        card.Requests.Count.ShouldBe(sent);
        (await scenario.LoadRefundsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Decision_ThatSaysTwoThings_OrIsUnknown_IsRefused()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();

        var both = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            UnconfirmedRefunds =
            [
                new UnconfirmedRefundDecision(1, UnconfirmedRefundAction.RecordAsRefunded),
                new UnconfirmedRefundDecision(1, UnconfirmedRefundAction.TreatAsNotRefunded)
            ]
        });

        both.Success.ShouldBeFalse();
        (await scenario.DecideAsync((UnconfirmedRefundAction)99)).Success.ShouldBeFalse();
        card.Requests.Count.ShouldBe(1);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Processing);
    }

    [Fact]
    public async Task CancelReturn_WithAnAnswerAboutAnEarlierRefund_IsRefused()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        card.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        card.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();
        await scenario.DecideAsync(UnconfirmedRefundAction.TreatAsNotRefunded);

        (await CancelAsync(1)).Success.ShouldBeFalse();
        (await CancelAsync(1, 2)).Success.ShouldBeFalse();
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Processing);
        (await CancelAsync(2)).Success.ShouldBeTrue();

        Task<CrudResult<Return>> CancelAsync(params int[] notMade) =>
            scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Mistake", RefundsNotMade = notMade });
    }

    /// <summary>Version 2.14.2 refunded the payment that staff chose, and saved nothing about it.</summary>
    [Fact]
    public async Task LeftoverRefund_OfAChosenPayment_IsNotPaidAgainThroughAnotherGateway()
    {
        var first = FakeRefundGateway.Register(_fixture, "first");
        var second = FakeRefundGateway.Register(_fixture, "second");
        var scenario = await LeaveRefundBehindAsync([("first", 60m), ("second", 50m)], second);

        var result = await scenario.RefundAsync(50m);

        result.Success.ShouldBeFalse();
        result.Messages.First().Message!.ShouldContain("could be paid twice");
        (first.TotalRefunded + second.TotalRefunded).ShouldBe(50m);
    }

    [Fact]
    public async Task LeftoverRefund_WithALargerManualPayment_IsNeverAskedToBePaidByHand()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await LeaveRefundBehindAsync([("manual", 60m), ("card", 50m)], card);

        (await scenario.RefundAsync(50m)).Success.ShouldBeFalse();
        var detail = await scenario.LoadDetailAsync();
        detail.HasUnconfirmedRefund.ShouldBeTrue();
        detail.ManualAmountDue.ShouldBe(0m);

        var recorded = await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded, 50m);

        recorded.Success.ShouldBeTrue(recorded.Messages.FirstOrDefault()?.Message);
        (await scenario.LoadRefundsAsync()).Single().ParentPaymentId.ShouldBe(scenario.Payments[1].Id);
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
        card.TotalRefunded.ShouldBe(50m);
    }

    [Fact]
    public async Task LeftoverRefund_ThatCanBelongToTwoPayments_AsksWhichOne()
    {
        FakeRefundGateway.Register(_fixture, "first");
        var second = FakeRefundGateway.Register(_fixture, "second");
        var scenario = await LeaveRefundBehindAsync([("first", 60m), ("second", 60m)], second);

        var unclear = await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded, 50m);
        unclear.Success.ShouldBeFalse();
        unclear.Messages.First().Message!.ShouldContain("Choose the payment");
        (await scenario.LoadRefundsAsync()).ShouldBeEmpty();

        (await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded, 50m, scenario.Payments[1].Id)).Success.ShouldBeTrue();
        (await scenario.LoadRefundsAsync()).Single().ParentPaymentId.ShouldBe(scenario.Payments[1].Id);
        second.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LeftoverRefund_ThatTheGatewayReported_IsNotRecordedTwice()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await LeaveRefundBehindAsync([("first", 60m), ("card", 50m)], card);
        await scenario.ReceiveRefundWebhookAsync(card.ReferenceOf(ReturnRefundPlans.GetIdempotencyKey(scenario.ReturnId, 1)), scenario.Payments[1], 50m);

        var result = await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded, 50m);

        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        var refund = (await scenario.LoadRefundsAsync()).Single();
        var ret = await scenario.LoadAsync();
        ret.Status.ShouldBe(ReturnStatus.Completed);
        ret.RefundPaymentId.ShouldBe(refund.Id);
        card.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LeftoverRefund_ThatWasNotMade_IsSentWithANewKey()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.LeaveBehindByOlderVersionAsync(TimeSpan.FromHours(3));

        (await scenario.DecideAsync(UnconfirmedRefundAction.TreatAsNotRefunded)).Success.ShouldBeTrue();

        card.Requests.Single().IdempotencyKey.ShouldBe($"return-refund-{scenario.ReturnId:N}-2");
    }

    [Fact]
    public async Task LeftoverRefund_OfAnotherReturn_CountsUntilStaffAnswered()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 100m)]);
        var other = await scenario.AddReturnAsync();
        await scenario.LeaveBehindByOlderVersionAsync(TimeSpan.FromHours(3), other);

        (await scenario.RefundAsync(60m)).Success.ShouldBeFalse();
        card.Requests.ShouldBeEmpty();

        (await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = other, Reason = "Mistake" })).Success.ShouldBeFalse();
        (await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = other, Reason = "Mistake", RefundsNotMade = [1] })).Success.ShouldBeTrue();
        (await scenario.RefundAsync(60m)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task SendAgain_FromANewWindow_SendsTheSameRequest()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, Reason = "Arrived damaged" });

        await scenario.RefundAsync();

        card.Requests.Count.ShouldBe(2);
        card.Requests[0].Reason.ShouldBe("Arrived damaged");
        JsonSerializer.Serialize(card.Requests[1]).ShouldBe(JsonSerializer.Serialize(card.Requests[0]));
    }

    [Theory]
    [InlineData(54, 2)]
    [InlineData(55, 1)]
    [InlineData(56, 1)]
    public async Task SendAgain_IsPossibleForLessThan55Minutes_AlsoWhenANoteChangedTheReturn(int minutes, int requests)
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();
        await scenario.AgeRefundsAsync(TimeSpan.FromMinutes(minutes));
        await scenario.Returns.UpdateReturnNotesAsync(new UpdateReturnNotesParameters { ReturnId = scenario.ReturnId, StaffNotes = "x" });

        await scenario.RefundAsync();

        card.Requests.Count.ShouldBe(requests);
        card.TotalRefunded.ShouldBe(50m);
    }

    [Fact]
    public async Task SendAgain_ThatFailsAgain_KeepsTheTimeOfTheFirstAttempt()
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.RefundAsync();
        await scenario.AgeRefundsAsync(TimeSpan.FromMinutes(50));
        await scenario.RefundAsync();
        await scenario.AgeRefundsAsync(TimeSpan.FromMinutes(6));

        await scenario.RefundAsync();

        card.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task EraseCustomer_RemovesTheReasonThatStaffTyped()
    {
        FakeRefundGateway.Register(_fixture, "card").Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);
        await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, Reason = "Alice called" });
        JsonSerializer.Serialize((await scenario.LoadAsync()).ExtendedData).ShouldContain("Alice called");

        await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = scenario.Invoice.CustomerId,
            Reason = "Customer request",
            AllowEraseWithOpenOrders = true,
            ActorUserName = "Tester"
        });

        JsonSerializer.Serialize((await scenario.LoadAsync()).ExtendedData).ShouldNotContain("Alice");
        var refund = (await scenario.LoadDetailAsync()).Refunds.Single();
        refund.Status.ShouldBe(ReturnRefundPartStatus.Unconfirmed);
        refund.CanSendAgain.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task UndefinedReturnType_IsRefusedEverywhere(int type)
    {
        var card = FakeRefundGateway.Register(_fixture, "card");
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(50m, [("card", 50m)]);

        ShouldAskForAType(await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, ReturnTypeOverride = (ReturnType)type }));
        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Received);
        card.Requests.ShouldBeEmpty();

        var line = (await scenario.LoadAsync()).LineItems!.Single();
        await scenario.Returns.CancelReturnAsync(new CancelReturnParameters { ReturnId = scenario.ReturnId, Reason = "Start again" });
        ShouldAskForAType(await RequestAsync((ReturnType)type));
        var requested = await RequestAsync(ReturnType.Refund);
        requested.Success.ShouldBeTrue(requested.Messages.FirstOrDefault()?.Message);
        ShouldAskForAType(await scenario.Returns.ApproveReturnAsync(new ApproveReturnParameters { ReturnId = requested.ResultObject!.Id, ReturnType = (ReturnType)type }));

        Task<CrudResult<Return>> RequestAsync(ReturnType returnType) =>
            scenario.Returns.CreateReturnRequestAsync(new CreateReturnRequestParameters
            {
                InvoiceId = scenario.Invoice.Id,
                ReturnType = returnType,
                LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = line.OriginalLineItemId, QuantityRequested = 1, ReturnReasonId = line.ReturnReasonId }]
            });

        static void ShouldAskForAType(CrudResult<Return> result)
        {
            result.Success.ShouldBeFalse();
            result.Messages.First().Message!.ShouldContain("Choose how to settle");
        }
    }

    [Fact]
    public async Task PreviewRefund_WithEveryPossibleAnswer_ChangesNothingInTheDatabase()
    {
        FakeRefundGateway.Register(_fixture, "card").Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [("card", 70m), ("manual", 30m)]);
        await scenario.RefundAsync();
        var before = await DescribeAsync();

        foreach (var action in Enum.GetValues<UnconfirmedRefundAction>())
        {
            foreach (var paid in new decimal?[] { null, 30m, 31m })
            {
                await scenario.Returns.PreviewRefundAsync(new ProcessReturnRefundParameters
                {
                    ReturnId = scenario.ReturnId,
                    ManualAmountPaid = paid,
                    StaffNotes = "changed",
                    ReturnTypeOverride = ReturnType.Exchange,
                    OverrideRefundAmount = 90m,
                    UnconfirmedRefunds = [new UnconfirmedRefundDecision(1, action)]
                });
            }
        }

        (await DescribeAsync()).ShouldBe(before);

        async Task<string> DescribeAsync()
        {
            var ret = await scenario.LoadAsync();
            var payments = await _fixture.DbContext.Payments.AsNoTracking().CountAsync();
            return JsonSerializer.Serialize(new { ret.Status, ret.ReturnType, ret.StaffNotes, ret.DateUpdated, ret.ConcurrencyStamp, ret.ExtendedData, ret.RefundAmount, payments });
        }
    }

    /// <summary>A refund of 50 of the second payment was made, and 2.14.2 stopped before it could save that.</summary>
    private async Task<ReturnScenario> LeaveRefundBehindAsync((string, decimal)[] payments, FakeRefundGateway gateway)
    {
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(payments.Sum(p => p.Item2), payments);
        await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            OverrideRefundAmount = 50m,
            PaymentId = scenario.Payments[1].Id
        });
        gateway.TotalRefunded.ShouldBe(50m);
        await scenario.LeaveBehindByOlderVersionAsync(TimeSpan.FromMinutes(10));
        return scenario;
    }
}
