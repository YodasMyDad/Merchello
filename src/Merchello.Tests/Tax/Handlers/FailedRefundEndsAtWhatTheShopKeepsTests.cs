using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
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
/// Refunds that fail at the gateway after their tax was returned, and are made again. The sale at the tax provider, less its
/// returns, ends at what the shop keeps. The gateway's events go through the payment service. Every sale is 110.00 with 10 % tax.
/// </summary>
[Collection("Integration Tests")]
public class FailedRefundEndsAtWhatTheShopKeepsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly Mock<ITaxProviderManager> _providerManager = new();
    private readonly LedgerTaxProvider _provider = new();
    private Invoice _invoice = null!;
    private Payment _payment = null!;
    private int _refunds;

    /// <summary>Runs when the handler has read the order, and has not stored its request yet.</summary>
    private Func<Task>? _beforeRequest;

    public FailedRefundEndsAtWhatTheShopKeepsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _providerManager
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (_beforeRequest is { } other)
                {
                    _beforeRequest = null;
                    await other();
                }

                return [new RegisteredTaxProvider(_provider, new TaxProviderSetting { ProviderKey = "ledger", IsEnabled = true }, configuration: null)];
            });
    }

    /// <summary>
    /// "fail 1" is the gateway's event that the first refund failed, "made 1" that it was made after all. "split" is a refund
    /// that the gateway made in two, and "failpart 1 22" the failure of 22 of it. "lost" and "down" take the answer to the
    /// next request away, with and without the provider recording it; "retry" is the job. A step after "&" runs on another
    /// server while the provider works on the step before it, and a step after "~" just before that request is stored.
    /// "credit" is a return that is settled with store credit, which cannot fail.
    /// </summary>
    [Theory]
    [InlineData("refund 44, fail 1", 66)] // The customer is still owed the money
    [InlineData("refund 44, fail 1, refund 44", 66)]
    [InlineData("refund 110, fail 1, refund 110", 0)]
    [InlineData("refund 44, fail 1, refund 22, refund 33", 55)]
    [InlineData("refund 44, fail 1, refund 44, fail 2, refund 44", 66)]
    [InlineData("refund 44, fail 1, cancel", 0)]
    [InlineData("lost, refund 44, fail 1, refund 44, retry", 66)]
    [InlineData("lost, refund 44, fail 1, retry, refund 44", 66)]
    [InlineData("lost, refund 44, lost, retry, fail 1, refund 44, retry", 66)]
    [InlineData("lost, refund 44, fail 1, refund 55, retry", 55)]
    [InlineData("lost, refund 44, fail 1, cancel, retry", 0)]
    [InlineData("down, refund 44, fail 1, refund 44, retry", 66)]
    [InlineData("refund 44 & fail 1, refund 44", 66)]
    [InlineData("refund 44 & fail 1, refund 44, retry", 66)]
    [InlineData("refund 44, fail 1, refund 55 & refund 11", 44)]
    [InlineData("refund 44, refund 22 & fail 1, refund 44, retry", 44)]
    [InlineData("lost, refund 44 & fail 1, refund 44, retry", 66)]
    [InlineData("lost, refund 44, fail 1, retry & refund 44, retry", 66)]
    [InlineData("refund 44, fail 1, made 1", 66)]
    [InlineData("refund 44, fail 1, refund 44, made 1", 22)]
    [InlineData("refund 44, fail 1, refund 22, made 1", 44)]
    [InlineData("refund 44, fail 1, refund 44, made 1, fail 1, refund 22, made 1", 0)]
    [InlineData("refund 44, fail 1, refund 44, lost, made 1, retry", 22)]
    [InlineData("refund 44, fail 1, lost, refund 55, made 1, retry", 11)]
    [InlineData("lost, refund 44, fail 1, refund 44, made 1, retry", 22)]
    [InlineData("split 44, failpart 1 22", 66)]
    [InlineData("split 44, failpart 1 22, refund 22", 66)]
    [InlineData("split 44, failpart 1 22, refund 44", 44)]
    [InlineData("lost, split 44, failpart 1 22, retry", 66)]
    [InlineData("lost, split 44, failpart 1 22, refund 22, retry", 66)]
    [InlineData("split 44 & failpart 1 22", 66)]
    [InlineData("split 44 & failpart 1 22, refund 22", 66)]
    [InlineData("lost, split 44 & failpart 1 22, retry", 66)]
    [InlineData("lost, split 44, retry & failpart 1 22", 66)]
    [InlineData("split 44 ~ failpart 1 22", 88)]
    [InlineData("split 44 ~ failpart 1 22, refund 22", 66)]
    [InlineData("refund 44 ~ fail 1", 110)]
    [InlineData("refund 44 ~ fail 1, refund 44", 66)]
    [InlineData("refund 44, fail 1, credit 44", 66)]
    [InlineData("credit 22, refund 44 ~ fail 1", 88)]
    [InlineData("credit 22, refund 44, fail 1, refund 44", 44)]
    [InlineData("credit 22, split 44 & failpart 1 22, credit 22", 44)]
    [InlineData("lost, credit 22, refund 44, fail 1, retry", 88)]
    public async Task EndsAt(string steps, decimal expected)
    {
        foreach (var kind in new[] { "taxjar", "stripe" })
        {
            await SeedAsync(kind);
            foreach (var step in steps.Split(", "))
            {
                await DoAsync(step);
            }

            // An edit that changes nothing compares the sale with its returns
            await CreateHandler().HandleAsync(
                new InvoiceAggregateChangedNotification(_invoice, AggregateChangeType.Updated, AggregateChangeSource.Invoice),
                CancellationToken.None);

            var invoice = await LoadAsync();
            var log = $"{kind}: {string.Join("; ", _provider.Calls)}; notes: {string.Join(" | ", invoice.Notes?.Select(n => n.Description) ?? [])}";
            _provider.Net.ShouldBe(expected, log);
            _provider.NetTax.ShouldBe(expected / 11m, 0.02m, log);
            ShouldBeSettled(invoice, log);
        }
    }

    /// <summary>
    /// Any order of refunds, failures, late confirmations and lost answers on two servers. More can be returned than the
    /// customer has got while they are still owed money, but never more than was refunded at some time.
    /// </summary>
    [Theory]
    [InlineData("taxjar")]
    [InlineData("stripe")]
    public async Task GeneratedOrders_EndAtWhatTheShopKeeps(string kind)
    {
        var wrong = new List<string>();
        for (var seed = 0; seed < 50; seed++)
        {
            var random = new Random(seed);
            var steps = new List<string>();
            var most = 0m;
            await SeedAsync(kind);
            for (var i = 0; i < 8; i++)
            {
                var step = await PickAsync();
                var moment = random.Next(2) == 0 ? '&' : '~';
                if (step.StartsWith("refund", StringComparison.Ordinal) && random.Next(3) == 0)
                {
                    step += $" {moment} fail {random.Next(1, _refunds + 2)}";
                }
                else if (step.StartsWith("split", StringComparison.Ordinal) && random.Next(2) == 0)
                {
                    step += $" {moment} failpart {_refunds + 1} {int.Parse(step.Split(' ')[1], CultureInfo.InvariantCulture) / 2}";
                }

                await Do(step);
            }

            (_provider.AnswersBeforeFailure, _provider.DuringNextCall) = (null, null);
            await Do("retry");
            var refunded = await GetRefundedAsync();
            Check(110m - most, 110m - refunded);
            if (refunded < 110m)
            {
                await Do($"refund {110m - refunded}");
            }

            await Do("retry");
            Check(0m, 0m);

            var invoice = await LoadAsync();
            ShouldBeSettled(invoice, $"seed {seed}: {string.Join(", ", steps)}");

            async Task Do(string step)
            {
                steps.Add(step);
                var added = step.StartsWith("refund", StringComparison.Ordinal) ? decimal.Parse(step.Split(' ')[1], CultureInfo.InvariantCulture) : 0m;
                most = Math.Max(most, await GetRefundedAsync() + added);
                await DoAsync(step);
                most = Math.Max(most, await GetRefundedAsync());
            }

            async Task<string> PickAsync()
            {
                var left = 110m - await GetRefundedAsync();
                var payments = await GetRefundsAsync();
                var failed = payments.Where(p => !p.PaymentSuccess && Math.Abs(p.Amount) <= left && !p.TransactionId!.Contains('b')).ToList();
                return random.Next(8) switch
                {
                    0 or 1 or 2 when left >= 11m => $"refund {11 * random.Next(1, (int)(left / 11m) + 1)}",
                    3 when left >= 22m => $"split {22 * random.Next(1, (int)(left / 22m) + 1)}",
                    4 or 5 when _refunds > 0 => $"fail {random.Next(1, _refunds + 1)}",
                    6 when failed.Count > 0 => $"made {failed[random.Next(failed.Count)].TransactionId!.Split('_')[1]}",
                    7 => "lost",
                    _ => "retry"
                };
            }

            void Check(decimal least, decimal highest)
            {
                if (_provider.Net < least || _provider.Net > highest)
                {
                    wrong.Add($"seed {seed}: provider {_provider.Net}, not {least} to {highest}: {string.Join(", ", steps)} | {string.Join("; ", _provider.Calls)}");
                }
            }
        }

        wrong.ShouldBeEmpty();
    }

    /// <summary>Staff only have to correct the provider when it has, or will have, a return for the refund.</summary>
    [Theory]
    [InlineData("refund 44, fail 1", 1)]
    [InlineData("lost, refund 44, fail 1", 1)]
    [InlineData("split 44, failpart 1 22", 1)]
    [InlineData("lost, split 44, failpart 1 22", 1)]
    [InlineData("untaxed 44, fail 1", 0)]
    public async Task StaffAreTold(string steps, int notes)
    {
        await SeedAsync("taxjar");
        foreach (var step in steps.Split(", "))
        {
            await DoAsync(step);
        }

        (await LoadAsync()).Notes.Count(n => n.Description!.Contains("already has a tax return for it")).ShouldBe(notes);
    }

    /// <summary>The failure can be reported before the refund's own notification reaches the tax provider.</summary>
    [Fact]
    public async Task RefundThatFailedBeforeItsReturn_IsNotReturned()
    {
        await SeedAsync("taxjar");
        await DoAsync("untaxed 44");
        var refund = (await GetRefundsAsync()).Single();
        await DoAsync("fail 1");

        await CreateHandler().HandleAsync(new PaymentRefundedNotification(_payment, refund), CancellationToken.None);

        _provider.Net.ShouldBe(110m);
    }

    private static void ShouldBeSettled(Invoice invoice, string log)
    {
        invoice.ExtendedData.ShouldNotContainKey(TaxLifecycleExtendedDataKeys.ReconciliationRequired, log);
        invoice.ExtendedData.ShouldNotContainKey(TaxLifecycleExtendedDataKeys.OpenRequest, log);
        TaxTransactionRetrySchedule.IsPending(invoice.ExtendedData).ShouldBeFalse(log);
    }

    private async Task DoAsync(string step)
    {
        if (step.Split(" & ") is [var first, var second])
        {
            _provider.DuringNextCall = () => OnAnotherServerAsync(() => DoAsync(second));
            await DoAsync(first);
            if (_provider.DuringNextCall != null)
            {
                // The first step had nothing to send
                _provider.DuringNextCall = null;
                await DoAsync(second);
            }

            return;
        }

        if (step.Split(" ~ ") is [var read, var before])
        {
            _beforeRequest = () => OnAnotherServerAsync(() => DoAsync(before));
            await DoAsync(read);
            if (_beforeRequest != null)
            {
                // The first step had nothing to send
                _beforeRequest = null;
                await DoAsync(before);
            }

            return;
        }

        var parts = step.Split(' ');
        switch (parts[0])
        {
            case "refund":
                await RefundAsync($"re_{++_refunds}", Amount(1));
                break;
            case "split":
                _refunds++;
                await RefundAsync($"re_{_refunds},re_{_refunds}b", Amount(1));
                break;
            case "untaxed":
                await RefundAsync($"re_{++_refunds}", Amount(1), isReturned: false);
                break;
            case "credit":
                await CreditAsync(Amount(1));
                break;
            case "fail":
                await FailAsync($"re_{parts[1]}", amount: null);
                break;
            case "failpart":
                await FailAsync($"re_{parts[1]}b", Amount(2));
                break;
            case "made":
                var refund = (await GetRefundsAsync()).Single(p => p.TransactionId == $"re_{parts[1]}");
                await RefundAsync($"re_{parts[1]}", Math.Abs(refund.Amount));
                break;
            case "cancel":
                await using (var db = _fixture.CreateDbContext())
                {
                    (await db.Invoices.SingleAsync(i => i.Id == _invoice.Id)).IsCancelled = true;
                    await db.SaveChangesAsync();
                }

                _fixture.DbContext.ChangeTracker.Clear();
                await CreateHandler().HandleAsync(new InvoiceCancelledNotification(_invoice, "Test", 1), CancellationToken.None);
                break;
            case "lost":
                (_provider.AnswersBeforeFailure, _provider.IsLost) = (0, true);
                break;
            case "down":
                (_provider.AnswersBeforeFailure, _provider.IsLost) = (0, false);
                break;
            case "retry":
                if (TaxTransactionRetrySchedule.IsPending((await LoadAsync()).ExtendedData))
                {
                    await CreateHandler().RetryAsync(_invoice.Id, CancellationToken.None);
                }

                break;
            default:
                throw new ArgumentException(step);
        }

        decimal Amount(int index) => decimal.Parse(parts[index], CultureInfo.InvariantCulture);
    }

    private async Task RefundAsync(string transactionId, decimal amount, bool isReturned = true)
    {
        var result = await Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            OriginalTransactionId = "pay_1",
            RefundTransactionId = transactionId,
            Amount = amount,
            WebhookEventId = Guid.NewGuid().ToString("N")
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
        if (isReturned)
        {
            await CreateHandler().HandleAsync(new PaymentRefundedNotification(_payment, result.ResultObject!), CancellationToken.None);
        }
    }

    private async Task CreditAsync(decimal amount)
    {
        var settled = new Return
        {
            InvoiceId = _invoice.Id,
            CustomerId = _invoice.CustomerId,
            RmaNumber = $"RMA-{Guid.NewGuid():N}"[..20],
            Status = ReturnStatus.Completed,
            ReturnType = ReturnType.StoreCredit,
            CurrencyCode = "USD",
            RefundAmount = amount,
            GiftCardId = Guid.NewGuid(),
            DateCompleted = DateTime.UtcNow
        };
        StoreCreditTaxReturn.Mark(settled);
        await using (var db = _fixture.CreateDbContext())
        {
            db.Returns.Add(settled);
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        await CreateHandler().HandleAsync(new ReturnRefundedNotification(settled, amount, giftCard: new GiftCard()), CancellationToken.None);
    }

    private async Task FailAsync(string transactionId, decimal? amount)
    {
        var before = (await GetRefundsAsync()).Where(p => !p.PaymentSuccess).Select(p => p.Id).ToHashSet();
        await Payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "stripe",
            OriginalTransactionId = "pay_1",
            RefundTransactionId = transactionId,
            Amount = amount,
            WebhookEventId = Guid.NewGuid().ToString("N")
        });
        _fixture.DbContext.ChangeTracker.Clear();
        var notes = new FailedRefundTaxNoteHandler(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), NullLogger<FailedRefundTaxNoteHandler>.Instance);
        foreach (var refund in (await GetRefundsAsync()).Where(p => !p.PaymentSuccess && !before.Contains(p.Id)))
        {
            await notes.HandleAsync(new PaymentRefundFailedNotification(refund, null), CancellationToken.None);
        }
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

    private TaxTransactionLifecycleHandler CreateHandler() =>
        new(
            _fixture.GetService<IInvoiceService>(),
            Payments,
            _providerManager.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICurrencyService>(),
            NullLogger<TaxTransactionLifecycleHandler>.Instance);

    private IPaymentService Payments => _fixture.GetService<IPaymentService>();

    private async Task SeedAsync(string kind)
    {
        _fixture.ResetDatabase();
        _provider.Kind = kind;
        _provider.Reset();
        _refunds = 0;
        var builder = _fixture.CreateDataBuilder();
        _invoice = builder.CreateInvoice(total: 110m);
        _invoice.AdjustedSubTotal = _invoice.SubTotal = 100m;
        _invoice.Tax = 10m;
        _invoice.CurrencyCode = _invoice.StoreCurrencyCode = "USD";
        _invoice.ShippingAddress.CountryCode = "US";
        _invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = "ledger";
        _invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = kind == "stripe" ? "taxcalc_1" : "INV-1";
        builder.CreateOrder(_invoice, status: OrderStatus.Processing);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _payment = (await Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = _invoice.Id, ProviderAlias = "stripe", TransactionId = "pay_1", Amount = 110m, CurrencyCode = "USD"
        })).ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();
        await CreateHandler().HandleAsync(new PaymentCreatedNotification(_payment), CancellationToken.None);
        _provider.Net.ShouldBe(110m);
    }

    private async Task<Invoice> LoadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == _invoice.Id);
    }

    private async Task<List<Payment>> GetRefundsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == _invoice.Id && p.PaymentType != PaymentType.Payment)
            .ToListAsync();
    }

    private async Task<decimal> GetRefundedAsync() =>
        (await GetRefundsAsync()).Where(p => p.PaymentSuccess).Sum(p => Math.Abs(p.Amount));
}
