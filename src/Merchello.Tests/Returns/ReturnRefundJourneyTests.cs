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
/// Random gateways, answers, crashes, webhooks and staff decisions: the money that moved is always what the return says.
/// </summary>
[Collection("Integration Tests")]
public class ReturnRefundJourneyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReturnRefundJourneyTests(ServiceTestFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task ProcessRefund_InRandomJourneysWithHonestStaff_PaysExactlyWhatTheReturnSays()
    {
        List<string> faults = [];
        for (var seed = 1; seed <= 60; seed++)
        {
            if (await JourneyAsync(seed) is { } fault)
            {
                faults.Add(fault);
            }
        }

        faults.ShouldBeEmpty();
    }

    [Fact]
    public async Task ProcessRefund_InRandomJourneysOfTwoReturnsWithDoubleClicks_NeverPaysMoreThanEachIsWorth()
    {
        List<string> faults = [];
        for (var seed = 1; seed <= 20; seed++)
        {
            if (await JourneyOfTwoReturnsAsync(seed) is { } fault)
            {
                faults.Add(fault);
            }
        }

        faults.ShouldBeEmpty();
    }

    private async Task<string?> JourneyAsync(int seed)
    {
        var random = new Random(seed);
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var gateways = new[] { "g1", "g2", "forgetful" }.ToDictionary(
            a => a,
            a => FakeRefundGateway.Register(_fixture, a, supportsRefundIdempotency: a != "forgetful"));
        var whole = FakeRefundGateway.Register(_fixture, "whole", supportsPartialRefunds: false);
        gateways["whole"] = whole;
        var aliases = new[] { "g1", "g2", "forgetful", "whole", "manual" };
        var payments = Enumerable.Range(0, random.Next(1, 4)).Select(_ => (aliases[random.Next(aliases.Length)], random.Next(100, 9000) / 100m)).ToArray();
        var total = payments.Sum(p => p.Item2);
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(total, payments, invoice: i =>
        {
            i.CurrencyCode = seed % 2 == 0 ? "EUR" : "GBP";
            i.PricingExchangeRate = seed % 2 == 0 ? 0.87m : null;
        });
        List<string> log = [$"seed {seed} payments {string.Join(",", payments)}"];
        for (var step = 0; step < 12; step++)
        {
            foreach (var g in gateways.Values)
            {
                g.Answers.Clear();
                for (var i = 0; i < 3; i++)
                {
                    g.Answers.Enqueue((FakeRefundAnswer)(step > 8 ? 0 : random.Next(4)));
                }
            }

            var detail = await scenario.Returns.BuildReturnDetailDtoAsync((await scenario.Returns.GetReturnAsync(scenario.ReturnId))!);
            var decisions = detail.Refunds.Where(r => r.Status == ReturnRefundPartStatus.Unconfirmed).Select(r =>
            {
                var made = Reference(scenario.ReturnId, r.Number) != null;
                var action = step <= 8 && random.Next(2) == 0 ? UnconfirmedRefundAction.SendAgain
                    : made ? UnconfirmedRefundAction.RecordAsRefunded : UnconfirmedRefundAction.TreatAsNotRefunded;
                return new UnconfirmedRefundDecision(r.Number, action);
            }).ToList();
            decimal? amount = random.Next(3) == 0 ? Math.Round(total * random.Next(30, 101) / 100m, 2) : null;
            Guid? paymentId = random.Next(4) == 0 ? scenario.Payments[random.Next(scenario.Payments.Count)].Id : null;
            if (step > 8)
            {
                (amount, paymentId) = (total, null);
            }

            // The webhook of one lost refund arrives
            if (random.Next(3) == 0 && detail.Refunds.FirstOrDefault(r => r.Status == ReturnRefundPartStatus.Unconfirmed && Reference(scenario.ReturnId, r.Number) != null) is { } lost)
            {
                await scenario.ReceiveRefundWebhookAsync(Reference(scenario.ReturnId, lost.Number)!, scenario.Payments.Single(p => p.Id == lost.PaymentId), lost.Amount);
                log.Add($"webhook {lost.Number}");
            }

            var service = scenario.Returns;
            var crash = step <= 8 && random.Next(5) == 0;
            if (crash)
            {
                service = ActivatorUtilities.CreateInstance<ReturnService>(_fixture.GetService<IServiceProvider>(), InterceptedScopeProviderFactory.Create(_fixture,
                    [new FailingCommandInterceptor("merchelloReturns", random.Next(1, 3), () => throw new TimeoutException("stopped"))]));
            }

            // Staff pay the manual part back when they see it, or later
            var preview = (await scenario.Returns.PreviewRefundAsync(Request(null))).ResultObject;
            decimal? paidByHand = preview is { ManualAmount: > 0m } && (step > 8 || random.Next(2) == 0) ? preview.ManualAmount : null;

            string outcome;
            try
            {
                var result = await service.ProcessRefundAsync(Request(paidByHand));
                outcome = result.Success ? "ok" : result.Messages.First().Message!;
            }
            catch (Exception ex) when (ex is TimeoutException || ex.GetBaseException() is TimeoutException)
            {
                outcome = "crash";
                await scenario.ExpireClaimAsync();
            }

            log.Add($"{step}: amount {amount} payment {payments.ElementAtOrDefault(scenario.Payments.FindIndex(p => p.Id == paymentId))} [{string.Join(",", decisions.Select(d => $"{d.Number}:{d.Action}"))}] by hand {paidByHand} -> {outcome}");
            var refunds = await scenario.LoadRefundsAsync();
            var sent = gateways.Values.Sum(g => g.TotalRefunded);
            var manual = refunds.Where(r => scenario.Payments.Single(p => p.Id == r.ParentPaymentId).PaymentProviderAlias == "manual").Sum(r => -r.Amount);
            var ret = await scenario.LoadAsync();
            if (sent + manual > total || scenario.Payments.Any(p => gateways.Values.Sum(g => g.RefundedFor(p.Id)) > p.Amount))
            {
                return $"PAID TOO MUCH {sent}+{manual}: {string.Join(" / ", log)}";
            }

            if (ret.Status == ReturnStatus.Completed)
            {
                return ret.RefundAmount == sent + manual && refunds.Sum(r => -r.Amount) == ret.RefundAmount
                    ? null
                    : $"SAYS {ret.RefundAmount} PAID {sent}+{manual}: {string.Join(" / ", log)}";
            }

            if (ret.Status == ReturnStatus.Received && sent + manual > 0m && outcome != "crash")
            {
                return $"RECEIVED BUT PAID {sent}+{manual}: {string.Join(" / ", log)}";
            }

            ProcessReturnRefundParameters Request(decimal? manualAmountPaid) => new()
            {
                ReturnId = scenario.ReturnId,
                OverrideRefundAmount = amount,
                PaymentId = paymentId,
                UnconfirmedRefunds = decisions,
                ManualAmountPaid = manualAmountPaid
            };
        }

        return $"STUCK: {string.Join(" / ", log)}";

        string? Reference(Guid returnId, int number)
        {
            foreach (var g in gateways.Values)
            {
                try
                {
                    return g.ReferenceOf(ReturnRefundPlans.GetIdempotencyKey(returnId, number));
                }
                catch (KeyNotFoundException)
                {
                }
            }

            return null;
        }
    }

    private async Task<string?> JourneyOfTwoReturnsAsync(int seed)
    {
        var random = new Random(seed * 7919);
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var gateways = new[] { "g1", "g2" }.ToDictionary(x => x, x => FakeRefundGateway.Register(_fixture, x));
        gateways["forgetful"] = FakeRefundGateway.Register(_fixture, "forgetful", supportsRefundIdempotency: false);
        string[] aliases = ["g1", "g2", "forgetful", "manual"];
        var payments = Enumerable.Range(0, random.Next(2, 5)).Select(_ => (aliases[random.Next(4)], random.Next(101, 7000) / 100m)).ToArray();
        var total = payments.Sum(p => p.Item2);
        var foreign = seed % 2 == 0;
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(total, payments, invoice: i =>
        {
            i.CurrencyCode = foreign ? "EUR" : "GBP";
            i.PricingExchangeRate = foreign ? 0.8731m : null;
            i.PricesIncludeTax = seed % 3 == 0;
        });
        var other = await scenario.AddReturnAsync();
        var worthA = Math.Round(total * random.Next(20, 71) / 100m, 2);
        var worth = new Dictionary<Guid, decimal> { [scenario.ReturnId] = worthA, [other] = total - worthA };
        List<string> log = [$"seed {seed} {string.Join(",", payments)} worth {worthA}/{total - worthA}"];
        for (var step = 0; step < 16; step++)
        {
            var id = random.Next(2) == 0 ? scenario.ReturnId : other;
            foreach (var g in gateways.Values)
            {
                g.Answers.Clear();
                for (var i = 0; i < 4; i++)
                {
                    g.Answers.Enqueue((FakeRefundAnswer)(step > 11 ? 0 : random.Next(4)));
                }
            }

            if (step > 11)
            {
                id = step % 2 == 0 ? scenario.ReturnId : other;
            }

            var detail = await scenario.Returns.BuildReturnDetailDtoAsync((await scenario.Returns.GetReturnAsync(id))!);
            var decisions = detail.Refunds.Where(r => r.Status == ReturnRefundPartStatus.Unconfirmed).Select(r =>
            {
                var made = Made(gateways, id, r.Number);
                return new UnconfirmedRefundDecision(r.Number, r.CanSendAgain && random.Next(2) == 0 ? UnconfirmedRefundAction.SendAgain
                    : made ? UnconfirmedRefundAction.RecordAsRefunded : UnconfirmedRefundAction.TreatAsNotRefunded);
            }).ToList();
            var parameters = new ProcessReturnRefundParameters { ReturnId = id, OverrideRefundAmount = worth[id], UnconfirmedRefunds = decisions };
            var preview = (await scenario.Returns.PreviewRefundAsync(parameters)).ResultObject;
            var byHand = preview?.ManualAmount > 0m && (step > 11 || random.Next(2) == 0) ? preview.ManualAmount : (decimal?)null;
            parameters = new ProcessReturnRefundParameters { ReturnId = id, OverrideRefundAmount = worth[id], UnconfirmedRefunds = decisions, ManualAmountPaid = byHand };
            var clicks = random.Next(1, 3);
            var results = await Task.WhenAll(Enumerable.Range(0, clicks).Select(_ => Task.Run(() => scenario.InScopeAsync(r => r.ProcessRefundAsync(parameters)))));
            log.Add($"{step}: {(id == other ? "B" : "A")} x{clicks} [{string.Join(",", decisions.Select(d => $"{d.Number}:{d.Action}"))}] hand {byHand} -> {string.Join(" | ", results.Select(r => r.Success ? "ok" : r.Messages.First().Message))}");

            var refunds = await scenario.LoadRefundsAsync();
            var returns = await _fixture.DbContext.Returns.AsNoTracking().Where(r => r.InvoiceId == scenario.Invoice.Id).ToListAsync();
            foreach (var ret in returns)
            {
                var sent = gateways.Values.Sum(g => g.Requests.Where(q => Belongs(ret.Id, q.IdempotencyKey)).Select(q => q.IdempotencyKey!).Distinct()
                    .Sum(k => g.PaidFor(k)));
                var manual = refunds.Where(p => Belongs(ret.Id, p.IdempotencyKey) && scenario.Payments.Single(x => x.Id == p.ParentPaymentId).PaymentProviderAlias == "manual").Sum(p => -p.Amount);
                if (sent + manual > worth[ret.Id])
                {
                    return $"PAID {sent}+{manual} OF {worth[ret.Id]}: {string.Join(" / ", log)}";
                }

                if (ret.Status == ReturnStatus.Completed && (sent + manual != worth[ret.Id] || ret.RefundAmount != worth[ret.Id]))
                {
                    return $"COMPLETED WITH {sent}+{manual} OF {worth[ret.Id]}, SAYS {ret.RefundAmount}: {string.Join(" / ", log)}";
                }
            }

            if (gateways.Values.Sum(g => g.TotalRefunded) > total || scenario.Payments.Any(p => gateways.Values.Sum(g => g.RefundedFor(p.Id)) > p.Amount))
            {
                return $"MORE THAN PAID: {string.Join(" / ", log)}";
            }
        }

        var open = await _fixture.DbContext.Returns.AsNoTracking().CountAsync(r => r.InvoiceId == scenario.Invoice.Id && r.Status != ReturnStatus.Completed);
        return open > 0 ? $"STUCK: {string.Join(" / ", log)}" : null;
    }

    private static bool Belongs(Guid returnId, string? key) =>
        key == $"return-refund-{returnId:N}" || key?.StartsWith($"return-refund-{returnId:N}-") == true;

    private static bool Made(Dictionary<string, FakeRefundGateway> gateways, Guid returnId, int number) =>
        gateways.Values.Any(g => g.PaidFor(ReturnRefundPlans.GetIdempotencyKey(returnId, number)) > 0m);
}
