using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;

namespace Merchello.Tests.Payments.Services;

/// <summary>One random journey of <see cref="RefundJourneyTests"/>.</summary>
/// <param name="hasEventIds">
/// Whether the gateway's events have IDs. When set, an event can also reach two servers at once. Without a value only the
/// events about a refund that was made have IDs, and there is one server.
/// </param>
internal sealed class RefundJourney(ServiceTestFixture fixture, Random random, bool gatewayRecognisesKeys, bool? hasEventIds = null)
{
    private sealed class GatewayRefund
    {
        public required string Reference { get; init; }
        public required string Key { get; init; }
        public required Guid PaymentId { get; init; }
        public required decimal Amount { get; init; }
        public required bool IsPaid { get; set; }
        public bool WillFail { get; init; }
        public RefundResult? Answer { get; set; }
    }

    private sealed record Event(string Kind, GatewayRefund Refund, string Id);

    private readonly object _lock = new();
    private readonly List<GatewayRefund> _refunds = [];
    private readonly List<Event> _events = [];
    private readonly List<Event> _delivered = [];
    private readonly StringBuilder _log = new();
    private ReturnScenario _scenario = null!;
    private int _keys;
    private List<Payment> Paid => _scenario.Payments;

    public async Task RunAsync(int steps)
    {
        Register();
        _scenario = await new ReturnScenario(fixture).ReceiveAsync(100m, [("card", 60m), ("card", 40m)]);
        for (var step = 0; step < steps; step++)
        {
            await StepAsync();
            await CheckAsync();
        }

        await EndAsync();
    }

    private void Register()
    {
        var provider = new Mock<IPaymentProvider>();
        provider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "card",
            DisplayName = "card",
            SupportsRefunds = true,
            SupportsPartialRefunds = true,
            SupportsRefundIdempotency = gatewayRecognisesKeys
        });
        provider
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .Returns((RefundRequest request, CancellationToken _) => AnswerAsync(request));
        fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("card", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, null));
    }

    private Task<RefundResult> AnswerAsync(RefundRequest request)
    {
        lock (_lock)
        {
            var key = request.IdempotencyKey!;
            if (gatewayRecognisesKeys && _refunds.FirstOrDefault(r => r.Key == key) is { } same)
            {
                Log($"  gateway repeats its answer for {Short(key)}: {same.Reference}");
                return Task.FromResult(same.Answer!);
            }

            var dice = random.Next(100);
            if (dice < 8)
            {
                Log($"  gateway never got {Short(key)}");
                throw new HttpRequestException("The connection was closed.");
            }

            var isRefused = dice < 30;
            var refund = new GatewayRefund
            {
                Reference = $"re_{_refunds.Count + 1}",
                Key = key,
                PaymentId = request.PaymentId,
                Amount = request.Amount!.Value,
                IsPaid = !isRefused,
                WillFail = !isRefused && random.Next(100) < 35
            };
            _refunds.Add(refund);
            if (isRefused)
            {
                // Some gateways name the refund that they refuse, and some send an event about it
                var refusal = random.Next(2) == 0 ? refund.Reference : null;
                refund.Answer = new RefundResult { Success = false, IsRefused = true, ErrorMessage = "Refused.", RefundTransactionId = refusal };
                if (random.Next(2) == 0)
                {
                    _events.Add(new Event("failed", refund, $"evt_f_{refund.Reference}"));
                }

                Log($"  gateway refuses {refund.Reference} {refund.Amount} (named: {refusal != null})");
                return Task.FromResult(refund.Answer);
            }

            refund.Answer = RefundResult.Successful(refund.Reference, refund.Amount);
            if (random.Next(100) < 70)
            {
                _events.Add(new Event("made", refund, $"evt_m_{refund.Reference}"));
            }

            var isLost = random.Next(100) < 45;
            Log($"  gateway pays {refund.Reference} {refund.Amount} key {Short(key)} lost: {isLost} will fail: {refund.WillFail}");
            return isLost
                ? throw new TaskCanceledException("The gateway did not answer in time.")
                : Task.FromResult(refund.Answer);
        }
    }

    private async Task StepAsync()
    {
        // Money that comes back does so at any moment, and the event follows later
        foreach (var refund in _refunds.Where(r => r.WillFail && r.IsPaid).ToList())
        {
            if (random.Next(100) < 25)
            {
                FailAtGateway(refund);
            }
        }

        switch (random.Next(100))
        {
            case < 30:
                await RefundAsync(NextKey(), elsewhere: false);
                break;
            case < 38:
                // Two members of staff on two servers
                var (first, second) = (NextKey(), random.Next(3) == 0 ? $"k{_keys}" : NextKey());
                await Task.WhenAll(RefundAsync(first, elsewhere: true), RefundAsync(second, elsewhere: true));
                break;
            case < 62:
                await DeliverAsync();
                break;
            case < 80:
                await AnswerQuestionAsync();
                break;
            case < 94:
                await ReturnAsync(random.Next(4) == 0 ? ReturnType.StoreCredit : null);
                break;
            default:
                await CancelReturnAsync();
                break;
        }
    }

    private void FailAtGateway(GatewayRefund refund)
    {
        refund.IsPaid = false;
        if (random.Next(4) == 0)
        {
            _events.Add(new Event("unclear", refund, $"evt_u_{refund.Reference}"));
        }

        _events.Add(new Event("failed", refund, $"evt_f_{refund.Reference}"));
        Log($"  {refund.Reference} fails at the gateway");
    }

    private string NextKey() => _keys > 0 && random.Next(100) < 15 ? $"k{random.Next(1, _keys + 1)}" : $"k{++_keys}";

    private async Task RefundAsync(string key, bool elsewhere)
    {
        Payment payment;
        decimal amount;
        lock (_lock)
        {
            payment = Paid[random.Next(2)];
            amount = random.Next(3) == 0 ? 40m : 20m;
        }

        var parameters = new ProcessRefundParameters { PaymentId = payment.Id, Amount = amount, Reason = "Damaged", IdempotencyKey = key };
        var result = elsewhere
            ? await OtherServer.RunAsync(() => InScopeAsync<IPaymentService, CrudOutcome>(async s => CrudOutcome.Of(await s.ProcessRefundAsync(parameters))))
            : await InScopeAsync<IPaymentService, CrudOutcome>(async s => CrudOutcome.Of(await s.ProcessRefundAsync(parameters)));

        Log($"refund {amount} of {payment.Amount} key {key}: {result}");
    }

    private async Task DeliverAsync()
    {
        var repeats = _delivered.Count > 0 && random.Next(100) < 25;
        var source = repeats ? _delivered : _events;
        if (source.Count == 0)
        {
            return;
        }

        var item = source[random.Next(source.Count)];
        if (hasEventIds != null && random.Next(100) < 20)
        {
            var both = await Task.WhenAll(OtherServer.RunAsync(() => DeliverAsync(item)), OtherServer.RunAsync(() => DeliverAsync(item)));
            if (both.Any(b => b) && !repeats)
            {
                _events.Remove(item);
                _delivered.Add(item);
            }

            return;
        }

        if (await DeliverAsync(item) && !repeats)
        {
            _events.Remove(item);
            _delivered.Add(item);
        }
    }

    private async Task<bool> DeliverAsync(Event item)
    {
        var refund = item.Refund;
        var payment = Paid.Single(p => p.Id == refund.PaymentId);
        var result = await InScopeAsync<IPaymentService, CrudOutcome>(async s => item.Kind == "made"
            ? CrudOutcome.Of(await s.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
            {
                ProviderAlias = "card",
                OriginalTransactionId = payment.TransactionId,
                RefundTransactionId = refund.Reference,
                Amount = refund.Amount,
                CurrencyCode = payment.CurrencyCode,
                WebhookEventId = hasEventIds == false ? null : item.Id
            }))
            : CrudOutcome.Of(await s.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
            {
                ProviderAlias = "card",
                RefundTransactionId = refund.Reference,
                OriginalTransactionId = payment.TransactionId,
                Amount = refund.Amount,
                IsOutcomeUnknown = item.Kind == "unclear",
                WebhookEventId = hasEventIds == true ? item.Id : null,
                Reason = item.Kind
            })));
        Log($"event {item.Kind} {refund.Reference}: {result}");
        return result.Success;
    }

    private async Task<bool> AnswerQuestionAsync()
    {
        var invoice = await LoadInvoiceAsync();
        var preview = await InScopeAsync<IPaymentService, List<Core.Payments.Dtos.UnconfirmedRefundDto>>(async s =>
            (await s.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = Paid[0].Id })).ResultObject?.UnconfirmedRefunds ?? []);
        var question = preview.FirstOrDefault(q => !q.IsReturnRefund);
        if (question == null)
        {
            return false;
        }

        var attempt = RefundAttempts.GetUnanswered(invoice).Single(a => a.Id == question.Id);
        var made = IsMade(attempt.Key, attempt.GatewayReference);
        var action = question.CanSendAgain && random.Next(3) == 0
            ? UnconfirmedRefundAction.SendAgain
            : made ? UnconfirmedRefundAction.RecordAsRefunded : UnconfirmedRefundAction.TreatAsNotRefunded;
        var result = await InScopeAsync<IUnconfirmedRefundService, CrudOutcome>(async s => CrudOutcome.Of(await s.ResolveAsync(new ResolveUnconfirmedRefundParameters
        {
            PaymentId = question.PaymentId,
            RefundId = question.Id,
            Action = action
        })));
        Log($"staff answer {action} for {Short(attempt.Key)} ({attempt.State}): {result}");
        return true;
    }

    private bool IsMade(string key, string? reference) =>
        (_refunds.LastOrDefault(r => r.Reference == reference) ?? _refunds.LastOrDefault(r => r.Key == key))?.IsPaid == true;

    private async Task ReturnAsync(ReturnType? type)
    {
        var decisions = await GetReturnDecisionsAsync(canSendAgain: true);
        var result = await InScopeAsync<IReturnService, CrudOutcome>(async s => CrudOutcome.Of(await s.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = _scenario.ReturnId,
            ReturnTypeOverride = type,
            OverrideRefundAmount = random.Next(3) == 0 ? 40m : null,
            UnconfirmedRefunds = decisions
        })));
        Log($"return {type} [{string.Join(", ", decisions)}]: {result}");
    }

    private async Task<List<UnconfirmedRefundDecision>> GetReturnDecisionsAsync(bool canSendAgain)
    {
        await using var db = fixture.CreateDbContext();
        var ret = await db.Returns.AsNoTracking().SingleAsync(r => r.Id == _scenario.ReturnId);
        var payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == ret.InvoiceId).ToListAsync();
        return (ReturnRefundPlans.Load(ret, payments, [])?.Unconfirmed ?? [])
            .Select(p => new UnconfirmedRefundDecision(p.Number,
                canSendAgain && gatewayRecognisesKeys && random.Next(3) == 0
                    ? UnconfirmedRefundAction.SendAgain
                    : IsMade(ReturnRefundPlans.GetIdempotencyKey(ret.Id, p.Number), null)
                        ? UnconfirmedRefundAction.RecordAsRefunded
                        : UnconfirmedRefundAction.TreatAsNotRefunded))
            .ToList();
    }

    private async Task CancelReturnAsync()
    {
        var notMade = (await GetReturnDecisionsAsync(canSendAgain: false)).Where(d => d.Action == UnconfirmedRefundAction.TreatAsNotRefunded).Select(d => d.Number).ToList();
        var result = await InScopeAsync<IReturnService, CrudOutcome>(async s => CrudOutcome.Of(await s.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = _scenario.ReturnId,
            Reason = "Mistake",
            RefundsNotMade = notMade
        })));
        Log($"cancel return [{string.Join(",", notMade)}]: {result}");
    }

    private async Task EndAsync()
    {
        Log("END");
        foreach (var refund in _refunds.Where(r => r.WillFail && r.IsPaid).ToList())
        {
            FailAtGateway(refund);
        }

        for (var round = 0; round < 12; round++)
        {
            foreach (var item in _events.ToList())
            {
                if (await DeliverAsync(item))
                {
                    _events.Remove(item);
                }

                await CheckAsync();
            }

            while (await AnswerQuestionAsync() && round++ < 12)
            {
                await CheckAsync();
            }

            var decisions = await GetReturnDecisionsAsync(canSendAgain: false);
            if (decisions.Count == 0 && _events.Count == 0)
            {
                break;
            }

            if (decisions.Count > 0)
            {
                await ReturnAsync(null);
                await CheckAsync();
            }

            foreach (var refund in _refunds.Where(r => r.WillFail && r.IsPaid).ToList())
            {
                FailAtGateway(refund);
            }
        }

        var invoice = await LoadInvoiceAsync();
        var notes = invoice.Notes.Select(n => n.Description ?? "").ToList();
        await using var db = fixture.CreateDbContext();
        foreach (var payment in Paid)
        {
            var recorded = (await db.Payments.AsNoTracking().Where(p => p.ParentPaymentId == payment.Id && p.PaymentSuccess).ToListAsync()).Sum(p => -p.Amount);
            var open = RefundAttempts.GetOpen(invoice).Where(a => a.PaymentId == payment.Id).Sum(a => a.Amount);
            var gone = Gone(payment);
            if (recorded + open != gone)
            {
                notes.ShouldContain(
                    n => n.Contains("could not be matched") || n.Contains("was made after all"),
                    $"payment of {payment.Amount}: recorded {recorded}, open {open}, gone {gone}, and staff were not told\n{_log}");
            }
        }
    }

    private decimal Gone(Payment payment) => _refunds.Where(r => r.PaymentId == payment.Id && r.IsPaid).Sum(r => r.Amount);

    private async Task CheckAsync()
    {
        await using var db = fixture.CreateDbContext();
        var credit = (await db.GiftCards.AsNoTracking().ToListAsync()).Sum(c => c.CurrentBalance);
        (Paid.Sum(Gone) + credit).ShouldBeLessThanOrEqualTo(100m, $"more went out than was paid (store credit {credit})\n{_log}");
        foreach (var payment in Paid)
        {
            var refundable = await InScopeAsync<IPaymentService, decimal>(async s =>
                (await s.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject?.RefundableAmount ?? 0m);
            (refundable + Gone(payment)).ShouldBeLessThanOrEqualTo(
                payment.Amount,
                $"{refundable} can be refunded while {Gone(payment)} of {payment.Amount} is gone\n{_log}\nNOTES\n{string.Join("\n", (await LoadInvoiceAsync()).Notes.Select(n => n.Description))}");
        }
    }

    private async Task<Invoice> LoadInvoiceAsync()
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _scenario.Invoice.Id);
    }

    private async Task<TResult> InScopeAsync<TService, TResult>(Func<TService, Task<TResult>> call) where TService : notnull
    {
        using var scope = fixture.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private void Log(string line)
    {
        lock (_log)
        {
            _log.AppendLine(line);
        }
    }

    private static string Short(string key) => key.Length > 24 ? $"{key[..16]}..{key[^4..]}" : key;

    private sealed record CrudOutcome(bool Success, string? Message)
    {
        public static CrudOutcome Of<T>(Core.Shared.Models.CrudResult<T> result) =>
            new(result.Success, result.Messages.FirstOrDefault()?.Message);
    }
}
