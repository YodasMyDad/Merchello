using Merchello.Core;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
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
/// Every state that the refund of a return can be in, against everything staff can do with it. The return is always worth
/// 100, and every answer is about refund 1.
/// </summary>
[Collection("Integration Tests")]
public class ReturnRefundStateTableTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string GiftCard = Constants.PaymentProviders.Aliases.GiftCard;

    private static readonly string[] Actions = ["refund", "send again", "only record it", "not made", "paid by hand"];

    /// <summary>
    /// What each action does: the answer, the status after it, the requests it sent and the money the customer has in total.
    /// The last column is a refund after the customer was erased. "-" is an answer that is not true, so nobody gives it.
    /// </summary>
    public static TheoryData<string, string[]> Table => new()
    {
        //                                        refund                     send again                 only record it             not made                   paid by hand               refund after erasure
        { "nothing sent",                        ["ok Completed 1 100",      "refused Received 0 0",    "refused Received 0 0",    "refused Received 0 0",    "refused Received 0 0",    "ok Completed 1 100"] },
        { "refused by the gateway",              ["ok Completed 1 100",      "refused Received 0 0",    "refused Received 0 0",    "refused Received 0 0",    "refused Received 0 0",    "ok Completed 1 100"] },
        { "planned, server stopped",             ["ok Completed 1 100",      "ok Completed 1 100",      "-",                       "ok Completed 1 100",      "refused Processing 0 0",  "refused Processing 0 0"] },
        { "unconfirmed, not made",               ["ok Completed 1 100",      "ok Completed 1 100",      "-",                       "ok Completed 1 100",      "refused Processing 0 0",  "refused Processing 0 0"] },
        { "unconfirmed, made",                   ["ok Completed 1 100",      "ok Completed 1 100",      "ok Completed 0 100",      "-",                       "refused Processing 0 100", "refused Processing 0 100"] },
        { "unconfirmed, made, key forgotten",    ["refused Processing 0 100", "refused Processing 0 100", "ok Completed 0 100",    "-",                       "refused Processing 0 100", "refused Processing 0 100"] },
        { "marked not made, next one made",      ["ok Completed 1 100",      "refused Processing 0 100", "refused Processing 0 100", "refused Processing 0 100", "refused Processing 0 100", "refused Processing 0 100"] },
        { "confirmed, rest refused",             ["ok Completed 1 100",      "refused Processing 0 60", "refused Processing 0 60", "refused Processing 0 60", "refused Processing 0 60", "ok Completed 1 100"] },
        { "confirmed, rest to pay by hand",      ["ok Processing 0 60",      "refused Processing 0 60", "refused Processing 0 60", "refused Processing 0 60", "ok Completed 0 100",      "ok Processing 0 60"] },
        { "confirmed",                           ["refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100"] },
        { "recorded only",                       ["refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100", "refused Completed 0 100"] },
        { "left over from 2.14.2, made",         ["refused Processing 0 100", "refused Processing 0 100", "ok Completed 0 100",    "-",                       "refused Processing 0 100", "refused Processing 0 100"] },
        { "left over from 2.14.2, not made",     ["refused Processing 0 0",  "refused Processing 0 0",  "-",                       "ok Completed 1 100",      "refused Processing 0 0",  "refused Processing 0 0"] }
    };

    [Theory]
    [MemberData(nameof(Table))]
    public async Task EveryAction_DoesWhatTheStateAllows(string state, string[] expected)
    {
        List<string> actual = [];
        for (var i = 0; i < Actions.Length; i++)
        {
            actual.Add(expected[i] == "-" ? "-" : await ActAsync(await ReachAsync(state), Actions[i]));
        }

        var erased = await ReachAsync(state);
        await ShouldLeaveTheRefundAloneAsync(erased, () => EraseCustomerAsync(erased.Scenario));
        actual.Add(await ActAsync(erased, "refund"));

        actual.ShouldBe(expected);
    }

    /// <summary>These change the return, and used to make an old refund look new.</summary>
    [Theory]
    [MemberData(nameof(Table))]
    public async Task StaffNoteAndRestock_ChangeNothingAboutTheRefund(string state, string[] expected)
    {
        foreach (var touch in new[] { "note", "restock" })
        {
            var reached = await ReachAsync(state);
            await ShouldLeaveTheRefundAloneAsync(reached, async () =>
            {
                var result = touch == "note"
                    ? await reached.Scenario.Returns.UpdateReturnNotesAsync(new UpdateReturnNotesParameters { ReturnId = reached.Scenario.ReturnId, StaffNotes = "Called the customer" })
                    : await reached.Scenario.Returns.RestockItemsAsync(new RestockReturnItemsParameters { ReturnId = reached.Scenario.ReturnId });
                result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
            });

            (await ActAsync(reached, "refund")).ShouldBe(expected[0], touch);
        }
    }

    private async Task<(ReturnScenario Scenario, List<FakeRefundGateway> Gateways)> ReachAsync(string state)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var card = FakeRefundGateway.Register(fixture, "card");
        // A gift card is the shop's own, so its refusal is a clear answer
        var giftCard = FakeRefundGateway.Register(fixture, GiftCard);
        (string, decimal)[] payments = state switch
        {
            "refused by the gateway" => [(GiftCard, 100m)],
            "confirmed, rest refused" => [("card", 60m), (GiftCard, 40m)],
            "confirmed, rest to pay by hand" => [("card", 60m), ("manual", 40m)],
            _ => [("card", 100m)]
        };
        var scenario = await new ReturnScenario(fixture).ReceiveAsync(100m, payments);
        (ReturnScenario, List<FakeRefundGateway>) reached = (scenario, [card, giftCard]);
        switch (state)
        {
            case "nothing sent":
                return reached;
            case "refused by the gateway" or "confirmed, rest refused":
                giftCard.Answers.Enqueue(FakeRefundAnswer.Failure);
                break;
            case "planned, server stopped":
                card.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
                var service = scenario.CreateService(InterceptedScopeProviderFactory.Create(fixture,
                    [new FailingCommandInterceptor("merchelloReturns", 2, () => throw new TimeoutException("stopped"))]));
                await Should.ThrowAsync<Exception>(() => service.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId }));
                await scenario.ExpireClaimAsync();
                return reached;
            case "unconfirmed, not made" or "left over from 2.14.2, not made":
                card.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
                break;
            case "marked not made, next one made":
                card.Answers.Enqueue(FakeRefundAnswer.LostBeforeRefund);
                card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
                break;
            case "unconfirmed, made" or "unconfirmed, made, key forgotten" or "recorded only" or "left over from 2.14.2, made":
                card.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
                break;
        }

        await scenario.RefundAsync();
        if (state == "marked not made, next one made")
        {
            await scenario.DecideAsync(UnconfirmedRefundAction.TreatAsNotRefunded);
        }
        else if (state == "recorded only")
        {
            await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded);
        }
        else if (state.EndsWith("key forgotten"))
        {
            await scenario.AgeRefundsAsync(TimeSpan.FromHours(1));
        }
        else if (state.StartsWith("left over"))
        {
            await scenario.LeaveBehindByOlderVersionAsync(TimeSpan.FromHours(3));
        }

        return reached;
    }

    private static async Task<string> ActAsync((ReturnScenario Scenario, List<FakeRefundGateway> Gateways) reached, string action)
    {
        var (scenario, gateways) = reached;
        var sent = gateways.Sum(g => g.Requests.Count);

        var result = action switch
        {
            "refund" => await scenario.RefundAsync(),
            "send again" => await scenario.DecideAsync(UnconfirmedRefundAction.SendAgain),
            "only record it" => await scenario.DecideAsync(UnconfirmedRefundAction.RecordAsRefunded),
            "not made" => await scenario.DecideAsync(UnconfirmedRefundAction.TreatAsNotRefunded),
            _ => await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = scenario.ReturnId, ManualAmountPaid = 40m })
        };

        var ret = await scenario.LoadAsync();
        var refunds = await scenario.LoadRefundsAsync();
        var byHand = refunds.Where(r => scenario.Payments.Single(p => p.Id == r.ParentPaymentId).PaymentProviderAlias == "manual").Sum(r => -r.Amount);
        var paid = gateways.Sum(g => g.TotalRefunded) + byHand;
        paid.ShouldBeLessThanOrEqualTo(100m);
        if (ret.Status == ReturnStatus.Completed)
        {
            ret.RefundAmount.ShouldBe(100m);
            refunds.Sum(r => -r.Amount).ShouldBe(paid);
        }

        if (!result.Success)
        {
            result.Messages.ShouldNotBeEmpty();
        }

        return $"{(result.Success ? "ok" : "refused")} {ret.Status} {gateways.Sum(g => g.Requests.Count) - sent} {paid:0}";
    }

    private static async Task ShouldLeaveTheRefundAloneAsync((ReturnScenario Scenario, List<FakeRefundGateway> Gateways) reached, Func<Task> action)
    {
        var before = await DescribeAsync();
        await action();
        (await DescribeAsync()).ShouldBe(before);

        async Task<string> DescribeAsync()
        {
            var detail = await reached.Scenario.LoadDetailAsync();
            var refunds = detail.Refunds.Select(r => $"{r.Number} {r.PaymentId} {r.Amount:0.00} {r.Status}");
            return $"{detail.Status} {detail.ManualAmountDue:0.00} {string.Join(", ", refunds)} {(await reached.Scenario.LoadRefundsAsync()).Count} {reached.Gateways.Sum(g => g.Requests.Count)}";
        }
    }

    private async Task EraseCustomerAsync(ReturnScenario scenario)
    {
        var erased = await fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = scenario.Invoice.CustomerId,
            Reason = "Customer request",
            AllowEraseWithOpenOrders = true,
            ActorUserName = "Tester"
        });
        erased.Success.ShouldBeTrue(erased.Messages.FirstOrDefault()?.Message);
    }
}
