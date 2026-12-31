using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// Random journeys against a gateway that loses answers and finishes late (never later than 14 minutes), and that can repeat
/// its errors for the same key. Staff capture, void, edit the total and record payments, on one server or on two. At the end
/// the gateway works again, and three clicks have to be enough to capture or void everything once.
/// </summary>
[Collection("Integration Tests")]
public class CaptureJourneyTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(7, false)]
    [InlineData(8, false)]
    [InlineData(9, true)]
    [InlineData(10, true)]
    [InlineData(11, true)]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(14, true)]
    [InlineData(15, true)]
    [InlineData(16, true)]
    public async Task NoJourneyTakesMoneyTwiceOrLeavesStaffStuck(int seed, bool replaysErrors)
    {
        fixture.ResetDatabase();
        var problems = new List<string>();
        int captured = 0, voided = 0, unclear = 0, journeys = 100;
        for (var j = 0; j < journeys; j++)
        {
            var journey = new Journey(fixture, new Random(seed * 1000 + j), $"{seed}_{j}", replaysErrors);
            try
            {
                await journey.RunAsync();
            }
            catch (Exception ex)
            {
                journey.Problems.Add($"THREW {ex.GetType().Name} {ex.Message}");
            }

            captured += journey.Captured;
            voided += journey.Voided;
            unclear += journey.Gateway.Lost;
            if (journey.Problems.Count > 0)
                problems.Add($"#{seed}/{j} [{journey.Gateway.Describe()}] {string.Join("; ", journey.Problems)}\n   {string.Join("\n   ", journey.Log)}");
        }

        output.WriteLine($"journeys={journeys} captured={captured} voided={voided} lostAnswers={unclear} problems={problems.Count}");
        problems.Count.ShouldBe(0, $"{problems.Count} of {journeys}\n" + string.Join("\n", problems.Take(6)));
    }

    private sealed class Journey(ServiceTestFixture fixture, Random random, string id, bool replaysErrors)
    {
        public List<string> Log { get; } = [];
        public List<string> Problems { get; } = [];
        public int Captured, Voided;
        public ModelGateway Gateway { get; } = new(random, replaysErrors);
        private Guid _invoiceId;
        private string _currency = "";
        private readonly List<Payment> _auths = [];
        private int _n;

        public async Task RunAsync()
        {
            PaymentProviderBase provider = random.Next(4) == 0 ? new OldStyleModelProvider(Gateway) : new ModelProvider(Gateway);
            CaptureTestDriver.Use(fixture, provider);
            var data = fixture.CreateDataBuilder();
            var invoice = data.CreateInvoice($"r{id}@example.com", total: 100m);
            await data.SaveChangesAsync();
            fixture.DbContext.ChangeTracker.Clear();
            (_invoiceId, _currency) = (invoice.Id, invoice.CurrencyCode);
            _auths.Add(await RecordAsync($"auth_{id}_1", 100m, PaymentCaptureStatus.Authorized));
            if (random.Next(4) == 0) _auths.Add(await RecordAsync($"auth_{id}_2", 70m, PaymentCaptureStatus.Authorized));
            Gateway.OnNewSend = CheckOwedAsync;

            for (var step = 0; step < random.Next(6, 16); step++) await StepAsync();

            // The gateway works again. Staff can pause and click.
            Log.Add("-- gateway healthy --");
            Gateway.IsHealthy = true;
            foreach (var auth in _auths)
            {
                for (var click = 0; click < 3 && (await ReadAsync(auth)).CaptureStatus == PaymentCaptureStatus.Authorized; click++)
                {
                    await AgeAsync(TimeSpan.FromMinutes(16));
                    await CaptureAsync(auth, null, null);
                    if ((await ReadAsync(auth)).CaptureStatus != PaymentCaptureStatus.Authorized) break;
                    if (await OwedAsync() <= 0m || click == 2) await VoidAsync(auth);
                }

                var saved = await ReadAsync(auth);
                var taken = Gateway.TakenOf(auth.TransactionId!);
                switch (saved.CaptureStatus)
                {
                    case PaymentCaptureStatus.Captured:
                        Captured++;
                        if (saved.Amount != taken) Problems.Add($"books say {saved.Amount}, gateway took {taken}");
                        break;
                    case PaymentCaptureStatus.Voided:
                        Voided++;
                        if (taken != 0m) Problems.Add($"voided but gateway took {taken}");
                        if (await OwedAsync() > 0m && !Gateway.WasVoidedByStaff(auth.TransactionId!)) Problems.Add("void instead of capture");
                        break;
                    default:
                        Problems.Add($"STUCK in {saved.CaptureStatus}");
                        break;
                }

                if (Gateway.CountOf(auth.TransactionId!) > 1) Problems.Add($"CAPTURED {Gateway.CountOf(auth.TransactionId!)} TIMES");
            }
        }

        private async Task StepAsync()
        {
            var auth = _auths[random.Next(_auths.Count)];
            decimal? amount = random.Next(3) switch { 0 => null, 1 => random.Next(1, 100), _ => 40m };
            switch (random.Next(13))
            {
                case 0 or 1 or 2 or 3: await CaptureAsync(auth, amount, random.Next(3) == 0 ? "run-1" : null); break;
                case 4: await CrashAsync(auth, amount); break;
                case 5: await AgeAsync(TimeSpan.FromMinutes(random.Next(4) switch { 0 => 2, 1 => 6, 2 => 16, _ => 60 * 25 })); break;
                case 6: await AgeAsync(TimeSpan.FromMinutes(6)); break;
                case 7: if (random.Next(3) == 0) await VoidAsync(auth); break;
                case 8:
                {
                    var paid = await RecordAsync($"bank_{id}_{++_n}", random.Next(5, 40), PaymentCaptureStatus.Captured, "manual");
                    Log.Add($"bank {paid.Amount}");
                    if (random.Next(2) == 0)
                    {
                        var refund = await fixture.GetService<IPaymentService>().RecordManualRefundAsync(
                            new RecordManualRefundParameters { PaymentId = paid.Id, Amount = Math.Min(5m, paid.Amount), Reason = "x" });
                        Log.Add($"refund 5 {Text(refund)}");
                    }

                    break;
                }
                case 9:
                {
                    await using var db = fixture.CreateDbContext();
                    var i = await db.Invoices.SingleAsync(x => x.Id == _invoiceId);
                    i.Total = random.Next(20, 130);
                    await db.SaveChangesAsync();
                    Log.Add($"edit total {i.Total}");
                    break;
                }
                case 10: await WebhookAsync(auth); break;
                case 11:
                {
                    Log.Add("two servers: capture+capture");
                    await Task.WhenAll(OtherServer.RunAsync(() => CaptureAsync(auth, amount, null)), OtherServer.RunAsync(() => CaptureAsync(auth, random.Next(2) == 0 ? amount : 55m, null)));
                    break;
                }
                case 12:
                {
                    Log.Add("two servers: capture+void/webhook");
                    var isVoid = random.Next(3) == 0;
                    await Task.WhenAll(OtherServer.RunAsync(() => CaptureAsync(auth, amount, null)), OtherServer.RunAsync(() => isVoid ? VoidAsync(auth) : WebhookAsync(auth)));
                    break;
                }
            }
        }

        private async Task CaptureAsync(Payment auth, decimal? amount, string? key)
        {
            using var scope = fixture.CreateScope();
            var r = await scope.ServiceProvider.GetRequiredService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = auth.Id, Amount = amount, IdempotencyKey = key });
            lock (Log) Log.Add($"capture {auth.TransactionId} {amount?.ToString() ?? "all"} key={key} -> {r.Success} {Text(r)} | {Gateway.Trace()}");
        }

        /// <summary>The server stops while the gateway answers: only what was saved before the call is left.</summary>
        private async Task CrashAsync(Payment auth, decimal? amount)
        {
            Dictionary<string, object>? before = null; Payment? row = null;
            Gateway.OnAnyCall = async () =>
            {
                if (before != null) return;
                await using var db = fixture.CreateDbContext();
                before = (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoiceId)).ExtendedData;
                row = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == auth.Id);
            };
            Log.Add("crash during:");
            await CaptureAsync(auth, amount, null);
            Gateway.OnAnyCall = null;
            if (before == null) return;
            await using var back = fixture.CreateDbContext();
            (await back.Invoices.SingleAsync(i => i.Id == _invoiceId)).ExtendedData = before;
            var p = await back.Payments.SingleAsync(x => x.Id == auth.Id);
            back.Entry(p).CurrentValues.SetValues(row!);
            await back.SaveChangesAsync();
        }

        private async Task VoidAsync(Payment auth)
        {
            using var scope = fixture.CreateScope();
            var r = await scope.ServiceProvider.GetRequiredService<IPaymentService>().VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = auth.Id });
            lock (Log) Log.Add($"void {auth.TransactionId} -> {r.Success} {Text(r)}");
        }

        private async Task WebhookAsync(Payment auth)
        {
            var taken = Gateway.TakenOf(auth.TransactionId!);
            if (taken <= 0m) return;
            using var scope = fixture.CreateScope();
            var other = random.Next(2) == 0;
            var r = await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = _invoiceId,
                ProviderAlias = "slow",
                TransactionId = other ? $"cap_{auth.TransactionId}" : auth.TransactionId!,
                OriginalTransactionId = auth.TransactionId,
                Amount = taken,
                CurrencyCode = _currency,
                CaptureStatus = PaymentCaptureStatus.Captured,
                WebhookEventId = $"evt_{auth.TransactionId}",
                AllowRecordOnExpiredInvoice = true
            });
            lock (Log) Log.Add($"webhook {taken} -> {r.Success} {Text(r)}");
        }

        private async Task AgeAsync(TimeSpan time)
        {
            await using var db = fixture.CreateDbContext();
            var invoice = await db.Invoices.Include(i => i.Payments).SingleAsync(i => i.Id == _invoiceId);
            foreach (var p in invoice.Payments!)
            {
                if (CaptureAttempts.FindOpen(invoice, p) is { } open)
                    CaptureAttempts.Save(invoice, open with { SentUtc = open.SentUtc - time, StartedUtc = open.StartedUtc - time });
            }
            await db.SaveChangesAsync();
            Gateway.Now += time;
            Log.Add($"wait {time.TotalMinutes} min | {Gateway.Trace()}");
        }

        private async Task<decimal> OwedAsync()
        {
            await using var db = fixture.CreateDbContext();
            var invoice = await db.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == _invoiceId);
            return invoice.Total - invoice.Payments!
                .Where(p => p.PaymentSuccess && (p.PaymentType != PaymentType.Payment || p.CaptureStatus == PaymentCaptureStatus.Captured))
                .Sum(p => p.PaymentType == PaymentType.Payment ? p.Amount : -Math.Abs(p.Amount));
        }

        private async Task CheckOwedAsync(string auth, decimal amount)
        {
            var owed = await OwedAsync();
            if (amount > owed + 0.01m) lock (Problems) Problems.Add($"sent {amount} but only {owed} is owed");
        }

        private async Task<Payment> ReadAsync(Payment p)
        {
            await using var db = fixture.CreateDbContext();
            return await db.Payments.AsNoTracking().SingleAsync(x => x.Id == p.Id);
        }

        private async Task<Payment> RecordAsync(string tx, decimal amount, PaymentCaptureStatus status, string alias = "slow")
        {
            var r = await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = _invoiceId,
                ProviderAlias = alias,
                TransactionId = tx,
                Amount = amount,
                CurrencyCode = _currency,
                CaptureStatus = status
            });
            r.Success.ShouldBeTrue(Text(r));
            return r.ResultObject!;
        }

        private static string Text<T>(CrudResult<T> r) => CaptureTestDriver.Text(r);
    }

    internal sealed class ModelGateway(Random random, bool replaysErrors)
    {
        private sealed record Capture(string Auth, string Key, decimal Amount, TimeSpan DoneAt);
        private readonly List<Capture> _captures = [];
        private readonly Dictionary<string, (TimeSpan At, bool IsError)> _keys = [];
        private readonly HashSet<string> _voided = [];
        private readonly List<string> _trace = [];
        private readonly bool _takesKeys = random.Next(4) != 0, _conflictIsFailure = random.Next(2) == 0;
        private readonly object _lock = new();
        public TimeSpan Now { get; set; } = TimeSpan.FromDays(1);
        public bool IsHealthy { get; set; }

        /// <summary>Null when look-ups fail now and then.</summary>
        public bool? CanLookUp { get; set; }

        public int Lost;
        public Func<string, decimal, Task>? OnNewSend;
        public Func<Task>? OnAnyCall;
        public TimeSpan? Lifetime => _takesKeys ? TimeSpan.FromHours(20) : null;
        public string Describe() => $"keys={_takesKeys} conflictIsFailure={_conflictIsFailure} replaysErrors={replaysErrors}";
        public string Trace() { lock (_lock) { var t = string.Join(",", _trace); _trace.Clear(); return t; } }

        public decimal TakenOf(string auth) { lock (_lock) return _captures.Where(c => c.Auth == auth && c.DoneAt <= Now).Sum(c => c.Amount); }
        public int CountOf(string auth) { lock (_lock) return _captures.Count(c => c.Auth == auth); }
        public bool WasVoidedByStaff(string auth) => _voided.Contains(auth);

        public async Task<PaymentCaptureResult> CaptureAsync(PaymentCaptureRequest request, bool hasKey = true)
        {
            if (OnAnyCall != null) await OnAnyCall();
            var amount = request.Amount ?? request.AuthorizedAmount ?? 100m;
            var key = hasKey && _takesKeys ? request.IdempotencyKey! : Guid.NewGuid().ToString("N");
            bool isNew;
            lock (_lock) isNew = !_keys.TryGetValue(key, out var k) || Now - k.At > TimeSpan.FromHours(24);
            if (isNew && OnNewSend != null) await OnNewSend(request.TransactionId, amount);
            lock (_lock)
            {
                if (!isNew)
                {
                    var done = _captures.FirstOrDefault(c => c.Key == key);
                    _trace.Add($"repeat {amount} done={done?.DoneAt <= Now}");
                    if (done != null)
                        return done.DoneAt <= Now
                            ? PaymentCaptureResult.Successful($"cap_{request.TransactionId}", done.Amount, random.Next(2) == 0)
                            : PaymentCaptureResult.Failure("409 being processed", _conflictIsFailure ? "409" : PaymentCaptureErrorCodes.OutcomeUnknown);
                    if (_keys[key].IsError && replaysErrors) throw new TimeoutException("500 (replayed)");
                }
                if (_voided.Contains(request.TransactionId)) { _trace.Add("refused: voided"); return PaymentCaptureResult.Failure("Authorization voided", "voided"); }
                var mode = IsHealthy ? 9 : random.Next(20) switch { 0 or 1 => 0, 2 or 3 or 4 or 5 => 1, 18 => 9, 19 => 8, var m => 2 + m % 5 };
                _trace.Add($"send {amount} mode={mode}");
                if (mode == 0) return PaymentCaptureResult.Failure("Refused", "refused");
                if (mode == 1) { Lost++; _keys[key] = (Now, true); throw new TimeoutException("never processed"); }
                var delay = mode is 2 or 3 or 4 ? TimeSpan.FromMinutes(random.Next(1, 15)) : TimeSpan.Zero;
                _keys[key] = (Now, false);
                _captures.Add(new Capture(request.TransactionId, key, amount, Now + delay));
                if (mode <= 6) { Lost++; if (mode % 2 == 0) throw new TimeoutException("lost"); return PaymentCaptureResult.Failure("502", PaymentCaptureErrorCodes.OutcomeUnknown); }
                return PaymentCaptureResult.Successful($"cap_{request.TransactionId}", amount, random.Next(2) == 0);
            }
        }

        public async Task<PaymentCaptureLookup> LookUpAsync(PaymentCaptureRequest request)
        {
            if (OnAnyCall != null) await OnAnyCall();
            lock (_lock)
            {
                if (CanLookUp == false) return PaymentCaptureLookup.Unknown;
                if (CanLookUp == null && !IsHealthy && random.Next(5) == 0) { _trace.Add("look-up failed"); return PaymentCaptureLookup.Unknown; }
                if (CanLookUp == null && !IsHealthy && random.Next(9) == 0) throw new TimeoutException("look-up");
                var taken = _captures.Where(c => c.Auth == request.TransactionId && c.DoneAt <= Now).Sum(c => c.Amount);
                _trace.Add($"look-up {taken}");
                return taken > 0m ? PaymentCaptureLookup.Captured(taken, $"cap_{request.TransactionId}") : PaymentCaptureLookup.Nothing;
            }
        }

        public PaymentVoidResult Void(string auth)
        {
            lock (_lock)
            {
                if (_captures.Any(c => c.Auth == auth)) return PaymentVoidResult.Failure("captured");
                _voided.Add(auth);
                return PaymentVoidResult.Successful(auth);
            }
        }
    }

    internal class ModelProvider(ModelGateway gateway) : PaymentProviderBase, IPaymentCaptureProvider
    {
        protected ModelGateway Gateway { get; } = gateway;
        public override PaymentProviderMetadata Metadata => new() { Alias = "slow", DisplayName = "Slow", SupportsAuthAndCapture = true };
        public TimeSpan? CaptureKeyLifetime => Gateway.Lifetime;
        public override IReadOnlyList<PaymentMethodDefinition> GetAvailablePaymentMethods() => [];
        public override Task<PaymentSessionResult> CreatePaymentSessionAsync(PaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override Task<PaymentResult> ProcessPaymentAsync(ProcessPaymentRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PaymentCaptureResult> CapturePaymentAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) => Gateway.CaptureAsync(request);
        public Task<PaymentCaptureLookup> GetCapturedAsync(PaymentCaptureRequest request, CancellationToken cancellationToken = default) => Gateway.LookUpAsync(request);
        public override Task<PaymentVoidResult> VoidPaymentAsync(string transactionId, CancellationToken cancellationToken = default) => Task.FromResult(Gateway.Void(transactionId));
    }

    /// <summary>A shop's subclass with the older capture, which takes no key.</summary>
    internal sealed class OldStyleModelProvider(ModelGateway gateway) : ModelProvider(gateway)
    {
        public override Task<PaymentCaptureResult> CapturePaymentAsync(string transactionId, decimal? amount = null, string? currencyCode = null, CancellationToken cancellationToken = default) =>
            Gateway.CaptureAsync(new PaymentCaptureRequest { TransactionId = transactionId, Amount = amount, AuthorizedAmount = transactionId.EndsWith("_2") ? 70m : 100m }, hasKey: false);
    }
}
