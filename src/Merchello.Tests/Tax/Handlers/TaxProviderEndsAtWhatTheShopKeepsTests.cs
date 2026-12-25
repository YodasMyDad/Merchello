using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Tax.Handlers;

/// <summary>
/// The sale at the tax provider, less its returns, ends at what the shop keeps, whatever staff and the customer do in which
/// order. Every invoice starts at 110.00 with 10 % tax.
/// </summary>
[Collection("Integration Tests")]
public class TaxProviderEndsAtWhatTheShopKeepsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<ITaxProviderManager> _providerManager = new();
    private readonly Ledger _provider = new();
    private Invoice _invoice = null!;

    public TaxProviderEndsAtWhatTheShopKeepsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _providerManager
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredTaxProvider(_provider, new TaxProviderSetting { ProviderKey = "ledger", IsEnabled = true }, configuration: null)
            ]);
    }

    /// <summary>
    /// "total" is an edit by staff, "undo" the failure of the last refund, and "down" makes the provider refuse the next
    /// request ("half" the one after it), after which "retry" is the job. "lost" and "lost2" are the same, but the provider
    /// does record the request and only its answer is lost.
    /// </summary>
    [Theory]
    [InlineData("pay 110, total 66, refund 44", 66)]
    [InlineData("pay 110, refund 44, total 66", 66)]
    [InlineData("pay 110, refund 44, total 50, refund 16", 50)]
    [InlineData("pay 110, total 66, refund 20, refund 24", 66)]
    [InlineData("pay 110, total 66, refund 50", 60)]
    [InlineData("pay 110, total 66, refund 44, refund 22, refund 44", 0)]
    [InlineData("pay 60, pay 50, total 66, refund 44", 66)]
    [InlineData("pay 60, refund 60", 0)]
    [InlineData("pay 60, total 60", 60)]
    [InlineData("pay 60, total 50, refund 10", 50)]
    [InlineData("pay 60, total 66, pay 6", 66)]
    [InlineData("pay 110, total 66, refund 44, undo", 66)]
    [InlineData("pay 110, total 66, refund 44, undo, refund 44", 66)]
    [InlineData("pay 110, refund 44, undo, refund 44", 66)]
    [InlineData("pay 110, refund 44, undo, total 66, refund 44", 66)]
    [InlineData("pay 110, refund 44, undo, refund 22, refund 33", 55)]
    [InlineData("pay 110, total 66, total 110", 110)]
    [InlineData("pay 110, total 66, refund 44, total 110", 66)]
    [InlineData("pay 110, total 66, refund 44, total 110, pay 44", 110)]
    [InlineData("pay 110, total 66, refund 44, total 88, pay 22, refund 11", 77)]
    [InlineData("pay 110, total 132", 110)]
    [InlineData("pay 110, total 132, pay 22", 132)]
    [InlineData("pay 110, total 132, refund 110", 0)]
    [InlineData("pay 110, total 66, refund 44, cancel", 0)]
    [InlineData("pay 110, total 66, refund 55, cancel", 0)]
    [InlineData("pay 110, refund 44, total 66, cancel", 0)]
    [InlineData("pay 110, total 66, refund 44, total 110, cancel", 0)]
    [InlineData("hold, pay 110, total 66, refund 44, release", 66)]
    [InlineData("pay 110, hold, total 66, refund 44, release", 66)]
    [InlineData("pay 110, down, total 66, refund 44, retry", 66)]
    [InlineData("pay 110, total 66, down, refund 55, refund 11, retry", 44)]
    [InlineData("down, pay 110, total 66, refund 44, retry", 66)]
    [InlineData("pay 110, half, total 66, refund 44, retry", 66)]
    [InlineData("pay 110, half, total 66, total 110, retry", 110)]
    [InlineData("pay 110, half, total 66, total 132, retry, pay 22, retry", 132)]
    [InlineData("pay 110, half, total 66, cancel, retry", 0)]
    [InlineData("down, pay 110, refund 44, total 66, refund 10, retry", 56)]
    [InlineData("down, pay 110, total 66, refund 44, cancel, retry", 0)]
    [InlineData("lost, pay 110, retry", 110)]
    [InlineData("lost, pay 110, total 66, refund 44, retry", 66)]
    [InlineData("lost, pay 110, cancel, retry", 0)]
    [InlineData("lost, pay 110, refund 44, cancel, retry", 0)]
    [InlineData("pay 110, total 66, cancel", 0)]
    [InlineData("pay 110, lost, total 66, retry", 66)]
    [InlineData("pay 110, lost, total 66, cancel, retry", 0)]
    [InlineData("pay 110, lost2, total 66, retry", 66)]
    [InlineData("pay 110, lost2, total 66, cancel, retry", 0)]
    [InlineData("pay 110, lost, refund 44, retry", 66)]
    [InlineData("pay 110, lost, refund 44, cancel, retry", 0)]
    [InlineData("pay 110, lost, refund 44, total 66, retry", 66)]
    [InlineData("pay 110, lost, refund 55, total 66, retry", 55)]
    [InlineData("pay 110, lost, refund 44, undo, refund 44, retry", 66)]
    [InlineData("pay 110, lost, cancel, retry", 0)]
    [InlineData("pay 110, together refund 11 refund 22", 77)]
    [InlineData("pay 110, together total 66 refund 44", 66)]
    [InlineData("pay 110, together refund 44 total 66", 66)]
    [InlineData("pay 110, together total 66 total 88, refund 22", 88)]
    [InlineData("pay 110, together refund 44 cancel", 0)]
    [InlineData("pay 110, together total 66 cancel", 0)]
    [InlineData("together pay 110 refund 44", 66)]
    [InlineData("together pay 110 total 66, refund 44", 66)]
    [InlineData("together pay 110 cancel", 0)]
    [InlineData("pay 110, lost, together refund 11 refund 22, retry", 77)]
    public async Task EndsAt(string steps, decimal expected)
    {
        foreach (var kind in new[] { "taxjar", "stripe" })
        {
            _provider.Kind = kind;
            _provider.Reset();
            await SeedAsync();
            foreach (var step in steps.Split(", "))
            {
                await DoAsync(step);
            }

            var invoice = await LoadAsync();
            var log = $"{kind}: {string.Join("; ", _provider.Calls)}; notes: {string.Join(" | ", invoice.Notes?.Select(n => n.Description) ?? [])}";
            _provider.Net.ShouldBe(expected, log);
            _provider.NetTax.ShouldBe(expected / 11m, 0.02m, log);
            invoice.ExtendedData.ShouldNotContainKey(TaxLifecycleExtendedDataKeys.ReconciliationRequired, log);
            invoice.ExtendedData.ShouldNotContainKey(TaxLifecycleExtendedDataKeys.OpenRequest, log);
            TaxTransactionRetrySchedule.IsPending(invoice.ExtendedData).ShouldBeFalse(log);
        }
    }

    /// <summary>A provider cannot take a return back, so staff have to raise the sale there.</summary>
    [Theory]
    [InlineData("pay 110, refund 44, pay 44")]
    [InlineData("pay 110, refund 44, total 154, pay 88")]
    [InlineData("pay 110, refund 44, total 66, total 110, pay 44")]
    public async Task PaidAgainAfterAReturn_TellsStaffOnce(string steps)
    {
        await SeedAsync();
        foreach (var step in steps.Split(", "))
        {
            await DoAsync(step);
        }

        await DoAsync("total " + (await LoadAsync()).Total);

        _provider.Net.ShouldBe(66m);
        var invoice = await LoadAsync();
        invoice.ExtendedData.ShouldContainKey(TaxLifecycleExtendedDataKeys.ReconciliationRequired);
        invoice.Notes!.Count(n => n.Description!.Contains("changed or paid again after a refund")).ShouldBe(1);
    }

    /// <summary>
    /// Any order of steps on one or two servers, with requests that fail or lose their answer, settled at the end by a
    /// refund, a payment or a cancellation.
    /// </summary>
    [Theory]
    [InlineData("taxjar", false, false)]
    [InlineData("taxjar", true, false)]
    [InlineData("taxjar", true, true)]
    [InlineData("stripe", false, false)]
    [InlineData("stripe", true, false)]
    [InlineData("stripe", true, true)]
    public async Task GeneratedOrders_EndAtWhatTheShopKeeps_OrTellStaff(string kind, bool answersGetLost, bool hasTwoServers)
    {
        const int orders = 80;
        _provider.Kind = kind;
        var wrong = new List<string>();
        var settledAlone = 0;
        for (var seed = 0; seed < orders; seed++)
        {
            var random = new Random(seed);
            var steps = new List<string>();
            _provider.Reset();
            await SeedAsync();
            await Do("pay 110");
            var isHeld = false;
            for (var i = 0; i < 7; i++)
            {
                var (paid, refunded, total) = await GetMoneyAsync();
                var kept = paid - refunded;
                var other = $"total {11 * random.Next(1, 13)}";
                await Do(random.Next(hasTwoServers ? 12 : 10) switch
                {
                    0 or 1 => $"total {11 * random.Next(1, 13)}",
                    2 or 3 when kept >= 11m => $"refund {11 * random.Next(1, (int)(kept / 11m) + 1)}",
                    4 when total > kept => $"pay {total - kept}",
                    5 => answersGetLost ? "lost" : "down",
                    6 => answersGetLost ? "lost2" : "half",
                    7 => (isHeld = !isHeld) ? "hold" : "release",
                    8 => "undo",
                    10 when kept >= 22m => $"together refund 11 {(random.Next(2) == 0 ? "refund 11" : other)}",
                    11 when kept >= 11m => $"together {other} refund 11",
                    _ => "retry"
                });
            }

            _provider.AnswersBeforeFailure = null;
            _provider.DuringNextCall = null;
            if (isHeld)
            {
                await Do("release");
            }

            await Do("retry");
            decimal expected;
            if (random.Next(3) == 0)
            {
                await Do("cancel");
                expected = 0m;
            }
            else
            {
                var money = await GetMoneyAsync();
                var open = money.Total - (money.Paid - money.Refunded);
                if (open != 0m)
                {
                    await Do(open > 0m ? $"pay {open}" : $"refund {-open}");
                }

                // More can only have been returned when a refund failed that was not made again
                expected = steps.Contains("undo") ? Math.Min(_provider.Net, money.Total) : money.Total;
            }

            await Do("retry");
            var invoice = await LoadAsync();
            if (invoice.ExtendedData.ContainsKey(TaxLifecycleExtendedDataKeys.ReconciliationRequired))
            {
                continue;
            }

            settledAlone++;
            if (_provider.Net != expected || invoice.ExtendedData.ContainsKey(TaxLifecycleExtendedDataKeys.OpenRequest))
            {
                wrong.Add($"seed {seed}: provider {_provider.Net}, shop {expected}: {string.Join(", ", steps)} | {string.Join("; ", _provider.Calls)}");
            }

            Task Do(string step)
            {
                steps.Add(step);
                return DoAsync(step);
            }
        }

        wrong.ShouldBeEmpty();
        settledAlone.ShouldBeGreaterThan(orders / 3);
    }

    /// <summary>Another server does not share the lock table of this one.</summary>
    private async Task OnAnotherServerAsync(Func<Task> action)
    {
        var table = (System.Collections.IDictionary)typeof(TaxTransactionLifecycleHandler)
            .GetField("InvoiceLocks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;
        table.Remove(_invoice.Id);
        await action();
    }

    private async Task DoAsync(string step)
    {
        var parts = step.Split(' ');
        var amount = parts.Length == 2 ? decimal.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 0m;
        var handler = CreateHandler();
        switch (parts[0])
        {
            case "pay":
                await handler.HandleAsync(new PaymentCreatedNotification(await AddPaymentAsync(amount, PaymentType.Payment)), CancellationToken.None);
                break;
            case "refund":
                var refund = await AddPaymentAsync(-amount, PaymentType.PartialRefund);
                await handler.HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);
                break;
            case "undo":
                await ChangeAsync(async db =>
                {
                    var last = (await db.Payments.Where(p => p.InvoiceId == _invoice.Id && p.PaymentType == PaymentType.PartialRefund && p.PaymentSuccess).ToListAsync())
                        .OrderBy(p => p.DateCreated).LastOrDefault();
                    if (last != null)
                    {
                        last.PaymentSuccess = false;
                    }
                });
                break;
            case "total":
                await ChangeAsync(async db =>
                {
                    var invoice = await db.Invoices.SingleAsync(i => i.Id == _invoice.Id);
                    var tax = Math.Round(amount / 11m, 2, MidpointRounding.AwayFromZero);
                    (invoice.SubTotal, invoice.AdjustedSubTotal, invoice.Tax, invoice.Total) = (amount - tax, amount - tax, tax, amount);
                    if (_provider.Kind == "stripe")
                    {
                        // Every edit calculates the tax again: StripeTaxProvider then returns a new calculation
                        invoice.ExtendedData = new Dictionary<string, object>(invoice.ExtendedData)
                        {
                            [Constants.ExtendedDataKeys.TaxProviderTransactionId] = "taxcalc_" + Guid.NewGuid().ToString("N")
                        };
                    }
                });
                await handler.HandleAsync(
                    new InvoiceAggregateChangedNotification(_invoice, AggregateChangeType.Updated, AggregateChangeSource.Invoice),
                    CancellationToken.None);
                break;
            case "cancel":
                await ChangeAsync(async db => (await db.Invoices.SingleAsync(i => i.Id == _invoice.Id)).IsCancelled = true);
                await handler.HandleAsync(new InvoiceCancelledNotification(_invoice, "Test", 1), CancellationToken.None);
                break;
            case "hold":
                await ChangeAsync(async db => (await db.Orders.SingleAsync(o => o.InvoiceId == _invoice.Id)).Status = OrderStatus.OnHold);
                break;
            case "release":
                await ChangeAsync(async db => (await db.Orders.SingleAsync(o => o.InvoiceId == _invoice.Id)).Status = OrderStatus.Processing);
                await handler.HandleAsync(
                    new OrderStatusChangedNotification(_invoice.Orders!.Single(), OrderStatus.OnHold, OrderStatus.Processing),
                    CancellationToken.None);
                break;
            case "together":
                // The second step runs on another server while the provider works on the first
                var second = string.Join(' ', parts[3..]);
                _provider.DuringNextCall = () => OnAnotherServerAsync(() => DoAsync(second));
                await DoAsync($"{parts[1]} {parts[2]}");
                if (_provider.DuringNextCall != null)
                {
                    // The first step had nothing to send
                    _provider.DuringNextCall = null;
                    await DoAsync(second);
                }

                break;
            case "lost":
                (_provider.AnswersBeforeFailure, _provider.IsLost) = (0, true);
                break;
            case "lost2":
                (_provider.AnswersBeforeFailure, _provider.IsLost) = (1, true);
                break;
            case "down":
                _provider.IsLost = false;
                _provider.AnswersBeforeFailure = 0;
                break;
            case "half":
                _provider.IsLost = false;
                _provider.AnswersBeforeFailure = 1;
                break;
            case "retry":
                if (TaxTransactionRetrySchedule.IsPending((await LoadAsync()).ExtendedData))
                {
                    await handler.RetryAsync(_invoice.Id, CancellationToken.None);
                }

                break;
            default:
                throw new ArgumentException(step);
        }
    }

    private TaxTransactionLifecycleHandler CreateHandler() =>
        new(
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<IPaymentService>(),
            _providerManager.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICurrencyService>(),
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

    private async Task SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        _invoice = builder.CreateInvoice(total: 110m);
        _invoice.SubTotal = 100m;
        _invoice.AdjustedSubTotal = 100m;
        _invoice.Tax = 10m;
        _invoice.CurrencyCode = "USD";
        _invoice.ShippingAddress.CountryCode = "US";
        _invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "ledger";
        _invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = _provider.Kind == "stripe" ? "taxcalc_" + Guid.NewGuid().ToString("N") : "INV-1";
        builder.CreateOrder(_invoice, status: OrderStatus.Processing);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Payment> AddPaymentAsync(decimal amount, PaymentType type)
    {
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = _invoice.Id,
            Amount = amount,
            CurrencyCode = "USD",
            PaymentSuccess = true,
            PaymentType = type,
            DateCreated = DateTime.UtcNow
        };
        await ChangeAsync(db =>
        {
            db.Payments.Add(payment);
            return Task.CompletedTask;
        });
        return payment;
    }

    private async Task ChangeAsync(Func<MerchelloDbContext, Task> change)
    {
        await using var db = _fixture.CreateDbContext();
        await change(db);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoice.Id);
    }

    private async Task<(decimal Paid, decimal Refunded, decimal Total)> GetMoneyAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == _invoice.Id && p.PaymentSuccess).ToListAsync();
        return (
            payments.Where(p => p.PaymentType == PaymentType.Payment).Sum(p => p.Amount),
            payments.Where(p => p.PaymentType == PaymentType.PartialRefund).Sum(p => -p.Amount),
            (await LoadAsync()).Total);
    }

    /// <summary>
    /// "taxjar": one order per id, created or replaced; returns are records of their own; a known reference succeeds.
    /// "stripe": a transaction per calculation, a reference is used once, the same idempotency key repeats the answer, only
    /// tax_ ids can be reversed. A full reversal takes back what is left.
    /// </summary>
    private sealed class Ledger : TaxProviderBase, ITaxTransactionLifecycleProvider
    {
        private readonly Dictionary<string, (decimal Amount, decimal Tax)> _sales = [];
        private readonly Dictionary<string, (string Sale, decimal Amount, decimal Tax)> _returns = [];
        private readonly Dictionary<string, string> _transactionByCalculation = [];
        private readonly HashSet<string> _saleReferences = [];

        public string Kind { get; set; } = "taxjar";
        public List<string> Calls { get; } = [];
        public decimal Net => _sales.Values.Sum(s => s.Amount) - _returns.Values.Sum(r => r.Amount);
        public decimal NetTax => _sales.Values.Sum(s => s.Tax) - _returns.Values.Sum(r => r.Tax);

        /// <summary>How many requests succeed before one fails.</summary>
        public int? AnswersBeforeFailure { get; set; }
        public bool IsLost { get; set; }
        public Func<Task>? DuringNextCall { get; set; }

        public void Reset()
        {
            _sales.Clear();
            _returns.Clear();
            _transactionByCalculation.Clear();
            _saleReferences.Clear();
            Calls.Clear();
            (AnswersBeforeFailure, IsLost, DuringNextCall) = (null, false, null);
        }

        public override TaxProviderMetadata Metadata => new(
            Alias: "ledger",
            DisplayName: "Ledger",
            Icon: "icon-calculator",
            Description: "Test provider",
            SupportsRealTimeCalculation: false,
            RequiresApiCredentials: false);

        public override Task<TaxCalculationResult> CalculateOrderTaxAsync(TaxCalculationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TaxTransactionLifecycleResult> CommitTransactionAsync(TaxTransactionCommitRequest request, CancellationToken cancellationToken = default) =>
            AnswerAsync($"commit {request.SubTotal + request.ShippingAmount + request.TotalTax}", () =>
            {
                var amount = request.SubTotal + request.ShippingAmount + request.TotalTax;
                if (Kind == "taxjar")
                {
                    _sales[request.TransactionId!] = (amount, request.TotalTax);
                    return TaxTransactionLifecycleResult.Succeeded(request.TransactionId);
                }

                if (!request.TransactionId!.StartsWith("taxcalc_", StringComparison.Ordinal))
                {
                    return TaxTransactionLifecycleResult.NotApplicable();
                }

                if (_transactionByCalculation.TryGetValue(request.TransactionId, out var known))
                {
                    return TaxTransactionLifecycleResult.Succeeded(known);
                }

                var revision = "0";
                request.ExtendedData?.TryGetValue(TaxLifecycleExtendedDataKeys.AmendmentSequence, out revision);
                if (!_saleReferences.Add(revision ?? "0"))
                {
                    return TaxTransactionLifecycleResult.Failed("The reference is already in use");
                }

                var id = "tax_" + Guid.NewGuid().ToString("N");
                _transactionByCalculation[request.TransactionId] = id;
                _sales[id] = (amount, request.TotalTax);
                return TaxTransactionLifecycleResult.Succeeded(id);
            });

        public Task<TaxTransactionLifecycleResult> VoidTransactionAsync(TaxTransactionVoidRequest request, CancellationToken cancellationToken = default) =>
            AnswerAsync("void", () =>
            {
                if (Kind == "taxjar")
                {
                    _sales.Remove(request.TransactionId);
                    return TaxTransactionLifecycleResult.Succeeded(request.TransactionId);
                }

                if (!request.TransactionId.StartsWith("tax_", StringComparison.Ordinal))
                {
                    return TaxTransactionLifecycleResult.NotApplicable();
                }

                var returns = _returns.Values.Where(r => r.Sale == request.TransactionId).ToList();
                _sales[request.TransactionId] = (returns.Sum(r => r.Amount), returns.Sum(r => r.Tax));
                return TaxTransactionLifecycleResult.Succeeded("reversal");
            });

        public Task<TaxTransactionLifecycleResult> RefundTransactionAsync(TaxTransactionRefundRequest request, CancellationToken cancellationToken = default) =>
            AnswerAsync($"refund {request.RefundAmount}", () =>
            {
                if (Kind == "stripe" && !request.OriginalTransactionId!.StartsWith("tax_", StringComparison.Ordinal))
                {
                    return TaxTransactionLifecycleResult.NotApplicable();
                }

                if (_returns.TryGetValue(request.RefundReference, out var known))
                {
                    return Kind == "stripe" && known.Amount != request.RefundAmount
                        ? TaxTransactionLifecycleResult.Failed("The idempotency key was used with other parameters")
                        : TaxTransactionLifecycleResult.Succeeded(request.RefundReference);
                }

                _returns[request.RefundReference] = (request.OriginalTransactionId!, request.RefundAmount, request.RefundTaxAmount);
                return TaxTransactionLifecycleResult.Succeeded(request.RefundReference);
            });

        private async Task<TaxTransactionLifecycleResult> AnswerAsync(string call, Func<TaxTransactionLifecycleResult> record)
        {
            if (DuringNextCall is { } other)
            {
                DuringNextCall = null;
                await other();
            }

            var isFailure = AnswersBeforeFailure == 0;
            AnswersBeforeFailure = isFailure ? null : AnswersBeforeFailure - 1;
            Calls.Add(call + (isFailure ? IsLost ? " (answer lost)" : " (refused)" : ""));
            if (!isFailure)
            {
                return record();
            }

            if (IsLost)
            {
                record();
            }

            return TaxTransactionLifecycleResult.Failed("Timeout");
        }
    }
}
