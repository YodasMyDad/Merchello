using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.Tax.Handlers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Checkout;

/// <summary>
/// What an order of 3 x 60.00 (20% tax) asks for after real edits, payments, refunds, returns for store credit and disputes.
/// Every screen, the reports and the tax provider must agree about it. Money that was given back is not asked again, but what
/// staff add afterwards is.
/// </summary>
[Collection("Integration Tests")]
public partial class RefundThenEditMoneyTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly ITestOutputHelper _output;
    private readonly MerchelloSettings _settings;
    private readonly string _previousCurrency;
    private readonly Mock<ITaxProviderManager> _providers = new();
    private readonly LedgerTaxProvider _provider = new();
    private Guid _id;
    private Guid _customer;
    private Guid _line;
    private int _number;
    private decimal _reportTax;

    public RefundThenEditMoneyTests(ServiceTestFixture fixture, ITestOutputHelper output)
    {
        (_fixture, _output) = (fixture, output);
        _settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        _previousCurrency = _settings.StoreCurrencyCode;
        _settings.StoreCurrencyCode = "GBP";
        _providers.Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new RegisteredTaxProvider(_provider, new TaxProviderSetting { ProviderKey = "ledger", IsEnabled = true }, configuration: null)]);
    }

    public void Dispose() => _settings.StoreCurrencyCode = _previousCurrency;

    /// <param name="steps">
    /// "units" is an edit, "fail" is the gateway that says that the last refund failed, "made" that it was made after all,
    /// and "old" makes all refunds so far those of a version before 2.14.2.
    /// </param>
    /// <param name="owed">What the shop may still ask for; negative is what it owes the customer.</param>
    /// <param name="kept">The sale that the reports and the tax provider must end with.</param>
    [Theory]
    [InlineData("pay 60, units 1", 0, 60)]
    [InlineData("pay 120, units 2, refund 60", 0, 60)]
    [InlineData("pay 180, refund 30, lost, won", 0, 150)]
    [InlineData("pay 180, lost, won, refund 30", 0, 150)]
    [InlineData("pay 180, units 2, lost, won, refund 60", 0, 120)]
    [InlineData("pay 180, units 2, refund 60, lost, won", 0, 120)]
    [InlineData("pay 120, units 2, lost, won, refund 30", 0, 90)]
    [InlineData("pay 180, credit 60, units 2, refund 60", 0, 60)]
    [InlineData("pay 180, credit 20, units 1, refund 120", 0, 40)]
    [InlineData("pay 180, refund 40, credit 20, units 1, refund 80", 0, 40)]
    [InlineData("pay 180, units 5, credit 20, units 1, refund 120", 0, 40)]
    [InlineData("pay 180, refund 60, units 4, pay 60", 0, 180)]
    [InlineData("pay 180, units 2, refund 60, units 3", 60, 120)]
    [InlineData("pay 180, units 2, refund 60, units 3, pay 60", 0, 180)]
    [InlineData("pay 180, units 2, refund 60, units 4", 120, 120)]
    [InlineData("pay 180, units 4, units 3", 0, 180)]
    [InlineData("pay 180, units 4, pay 60, refund 60, units 3", 0, 180)]
    [InlineData("pay 180, refund 60, pay 60", 0, 180)]
    [InlineData("pay 180, refund 30, units 4", 60, 150)]
    [InlineData("pay 180, refund 60, units 4", 60, 120)]
    // Refunded first, taken off later, and something added again
    [InlineData("pay 180, refund 60, units 2", 0, 120)]
    [InlineData("pay 180, refund 60, units 2, units 3", 60, 120)]
    [InlineData("pay 180, refund 60, units 2, units 3, pay 60", 0, 180)]
    [InlineData("pay 180, refund 30, refund 30, units 2, units 3", 60, 120)]
    // More refunds and payments
    [InlineData("pay 180, refund 60, pay 60, units 4", 60, 180)]
    [InlineData("pay 180, refund 60, pay 60, refund 30, units 4", 60, 150)]
    [InlineData("pay 100, pay 80, refund 120, units 4", 60, 60)]
    [InlineData("pay 180, refund 30, units 4, refund 30", 90, 120)]
    [InlineData("pay 180, credit 60, refund 30, units 4", 60, 90)]
    // Never paid in full, so a refund is due again
    [InlineData("pay 100, refund 20, pay 80", 20, 160)]
    [InlineData("pay 100, refund 100, pay 80", 100, 80)]
    [InlineData("pay 100, refund 20, pay 100", 0, 180)]
    [InlineData("pay 120, refund 30, units 2", 30, 90)]
    // Disputes
    [InlineData("pay 180, refund 60, lost, won, units 4", 60, 120)]
    [InlineData("pay 180, refund 60, lost, won, units 2, units 3", 60, 120)]
    // Refunds that failed, or were made after all
    [InlineData("pay 180, refund 60, units 4, fail", 60, 180)]
    [InlineData("pay 180, units 2, refund 60, units 3, fail", 0, 180)]
    [InlineData("pay 180, refund 60, units 4, fail, made", 60, 120)]
    [InlineData("pay 180, refund 60, units 4, fail, refund 60", 60, 120)]
    [InlineData("pay 180, refund 60, fail, made, units 4", 60, 120)]
    // Refunds from before this version keep the old rule, until something new happens
    [InlineData("pay 180, refund 30, old", 0, 150)]
    [InlineData("pay 100, refund 20, old, pay 80", 0, 160)]
    [InlineData("pay 180, refund 30, old, units 4", 60, 150)]
    [InlineData("pay 180, refund 30, old, refund 30, units 4", 60, 120)]
    public async Task Story(string steps, decimal owed, decimal kept)
    {
        await SeedAsync();
        foreach (var step in steps.Split(", "))
        {
            await DoAsync(step.Split(' ')[0], step.Contains(' ') ? decimal.Parse(step.Split(' ')[1]) : 0m);
        }

        var state = await ReadAsync();
        var story = $"{steps}: {state}";
        _output.WriteLine(story);
        state.Statement.ShouldBe(owed, story);
        (state.BalanceDue, state.Shown).ShouldBe((Math.Max(0m, owed), owed), story);
        await ShouldAskForAsync(Math.Max(0m, owed), story);
        if (!state.IsForStaff && owed == 0m)
        {
            state.Provider.ShouldBe(kept, story);
        }

        if (owed == 0m)
        {
            (state.TaxReport, state.Breakdown).ShouldBe((kept, kept), story);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task AnyOrderOfSteps_StatementReportsAndTaxProviderAgree(int block)
    {
        var wrong = new List<string>();
        var (compared, forStaff) = (0, 0);
        for (var seed = block * 1000; seed < (block * 1000) + 20; seed++)
        {
            var random = new Random(seed);
            await SeedAsync();
            var steps = new StringBuilder($"[{seed}]");
            var isLost = false;
            var raisedAfterRefund = false;
            for (var i = 0; i < 9; i++)
            {
                var now = await ReadAsync();
                var net = now.Paid - now.Refunded - now.ChargedBack;
                var (step, amount) = random.Next(9) switch
                {
                    0 or 1 when !isLost => ("units", random.Next(1, 6)),
                    2 or 3 when !isLost && now.Total > net => ("pay", random.Next(3) == 0 ? 20m : now.Total - net),
                    4 when !isLost && net > now.Credited => ("refund", Math.Min(net - now.Credited, 10m * random.Next(1, 7))),
                    5 when !isLost && net > 0m && now.Refunded + now.Credited + 20m <= now.Paid && net >= now.Credited + 20m => ("credit", 20m),
                    6 or 7 when !isLost && net > 0m => ("lost", 0m),
                    8 when isLost => ("won", 0m),
                    _ => (isLost ? "won" : "none", 0m)
                };
                if (step == "none")
                {
                    continue;
                }

                isLost = step == "lost" || (isLost && step != "won");
                raisedAfterRefund |= step == "units" && now.Refunded > 0m && 60m * amount > now.Total;
                steps.Append($" {step} {amount},");
                try
                {
                    await DoAsync(step, amount);
                }
                catch (Exception ex)
                {
                    wrong.Add($"{steps} threw {ex.Message.Split('\n')[0]}");
                    break;
                }

                var after = await ReadAsync();
                var excess = Math.Max(0m, after.Paid - after.Total);
                var kept = after.Total - Math.Max(0m, after.Refunded + after.Credited + after.ChargedBack - excess);
                if (kept >= 0m && (after.TaxReport != kept || after.Breakdown != kept))
                {
                    wrong.Add($"{steps} REPORTS tax {after.TaxReport}, breakdown {after.Breakdown}, expected {kept}");
                }

                if (after.Statement != after.Shown)
                {
                    wrong.Add($"{steps} STATEMENT {after.Statement}, order page {after.Shown}");
                }

                if (after.IsForStaff)
                {
                    forStaff++;
                    break;
                }

                if (!isLost && after.Shown == 0m && after.Paid >= after.Total)
                {
                    compared++;
                    if (after.Provider != kept)
                    {
                        wrong.Add($"{steps} PROVIDER {after.Provider}, expected {kept}; {string.Join("; ", _provider.Calls)}");
                        break;
                    }
                }
            }

            _output.WriteLine(steps.ToString());
        }

        _output.WriteLine($"compared {compared}, for staff {forStaff}");
        wrong.ShouldBeEmpty();
        compared.ShouldBeGreaterThan(20);
    }

    /// <summary>What an order with a refund asks for after staff add something: the link and the reminder use this amount.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnitAddedAfterAGoodwillRefund_OnlyTheUnitIsAsked(bool isRefundedFirst)
    {
        await SeedAsync();
        await DoAsync("pay", 180m);
        if (isRefundedFirst)
        {
            await DoAsync("refund", 30m);
            (await ReadAsync()).Statement.ShouldBe(0m);
        }

        await DoAsync("units", 4m);
        if (!isRefundedFirst)
        {
            await DoAsync("pay", 60m);
            await DoAsync("refund", 30m);
            (await ReadAsync()).Statement.ShouldBe(0m);
            return;
        }

        var status = await _fixture.GetService<IPaymentService>().GetInvoicePaymentStatusDetailsAsync(_id);
        status!.BalanceDue.ShouldBe(60m);
    }

    /// <summary>One product on two lines with other rates, and a discount on the second: both sides must take it off that line.</summary>
    [Fact]
    public async Task DiscountOnOneOfTwoLines_ReportAndTaxProviderHaveTheSameTax()
    {
        await SeedAsync();
        var second = Guid.Empty;
        await ChangeAsync(db =>
        {
            var line = db.LineItems.Single(l => l.Id == _line);
            line.Quantity = 2;
            var copy = _fixture.CreateDataBuilder().CreateLineItem(new Order { Id = line.OrderId!.Value }, name: "Product", quantity: 1, amount: 50m, taxRate: 5m);
            (copy.Sku, copy.OrderId, copy.Order) = (line.Sku, line.OrderId, null);
            _fixture.DbContext.ChangeTracker.Clear();
            db.LineItems.Add(copy);
            second = copy.Id;
            var invoice = db.Invoices.Single(i => i.Id == _id);
            (invoice.Tax, invoice.Total) = (22.5m, 172.5m);
        });
        await DoAsync("pay", 172.5m);
        var edit = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = _id, AuthorId = null, AuthorName = "Staff",
            Request = new EditInvoiceDto
            {
                EditReason = "Discount",
                LineItems = [new EditLineItemDto { Id = second, Discount = new LineItemDiscountDto { Type = DiscountValueType.Percentage, Value = 40m } }]
            }
        });
        edit.Success.ShouldBeTrue(edit.ErrorMessage);
        await ChangeAsync(db => SetProvider(db.Invoices.Single(i => i.Id == _id)));
        await CreateHandler().HandleAsync(new InvoiceAggregateChangedNotification(await LoadAsync(), AggregateChangeType.Updated, AggregateChangeSource.Invoice), CancellationToken.None);

        (decimal Kept, decimal Tax)[] steps = [(151.5m, 21.5m), (121.2m, 17.2m)];
        foreach (var (refund, (kept, tax)) in new[] { 21m, 30.3m }.Zip(steps))
        {
            await DoAsync("refund", refund);
            var state = await ReadAsync();
            var story = $"{state}; {string.Join("; ", _provider.Calls)}";
            _output.WriteLine($"{story}; report tax {_reportTax}, provider tax {_provider.NetTax}");
            (state.Statement, state.TaxReport, state.Breakdown, state.Provider).ShouldBe((0m, kept, kept, kept), story);
            (_reportTax, _provider.NetTax).ShouldBe((tax, tax), story);
        }
    }

    /// <summary>The outstanding list, the credit check, the pages of the shopper, the reminders, the dashboard and the payment link.</summary>
    private async Task ShouldAskForAsync(decimal owed, string story)
    {
        await ChangeAsync(db => db.Invoices.Single(i => i.Id == _id).DueDate = DateTime.UtcNow.AddDays(-3));
        using var scope = _fixture.CreateScope();
        var statements = ActivatorUtilities.CreateInstance<StatementService>(scope.ServiceProvider);
        var outstanding = await statements.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters { AccountCustomersOnly = false });
        outstanding.TotalItems.ShouldBe(owed > 0m ? 1 : 0, story);
        outstanding.Items.Sum(i => i.BalanceDue).ShouldBe(owed, story);
        (await statements.GetOutstandingBalanceAsync(_customer)).TotalOutstanding.ShouldBe(owed, story);
        (await _fixture.GetService<IReportingService>().GetOrderStatsAsync()).TotalOutstandingValue.ShouldBe(owed, story);

        // A trade customer at checkout
        var basket = (await LoadAsync()).BasketId ?? Guid.NewGuid();
        (await statements.GetOutstandingBalanceDuringCheckoutAsync(_customer, basket)).TotalOutstanding.ShouldBe(owed, story);

        // The pages of the shopper
        var confirmation = await _fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(_id);
        confirmation.ShouldNotBeNull().AmountDue.ShouldBe(owed, story);
        var lookup = _fixture.GetService<IOrderStatusLookupService>();
        var page = await lookup.GetOrderStatusByTokenAsync(await lookup.GenerateOrderStatusTokenAsync(await LoadAsync()));
        page.ShouldNotBeNull().AmountDue.ShouldBe(owed, story);

        // An order with money due is not sent as paid
        var paid = await _fixture.GetService<IPaymentService>().GetInvoicePaymentStatusDetailsAsync(_id);
        var invoice = await LoadAsync();
        if (paid!.Status != InvoicePaymentStatus.Refunded)
        {
            PaymentForDelivery.IsSettled(paid, invoice.Orders!.Single(), invoice.Total).ShouldBe(owed == 0m, story);
        }

        var asked = new List<decimal>();
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(p => p.PublishAsync(It.IsAny<InvoiceOverdueNotification>(), It.IsAny<CancellationToken>()))
            .Callback((InvoiceOverdueNotification n, CancellationToken _) => asked.Add(n.Invoice.Total))
            .Returns(Task.CompletedTask);
        await new InvoiceReminderService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), _fixture.GetService<IPaymentService>(), publisher.Object,
            NullLogger<InvoiceReminderService>.Instance).ProcessRemindersAsync(new InvoiceReminderSettings());
        asked.Count.ShouldBe(owed > 0m ? 1 : 0, story);

        var gateway = new PaymentLinkTestDriver(_fixture);
        var link = await gateway.CreateLinkAsync(await LoadAsync());
        (link.ResultObject?.Amount ?? 0m).ShouldBe(owed, $"{story}; {PaymentLinkTestDriver.Text(link)}");

        gateway.NextPayment = new PaymentResult { Success = true, Status = PaymentResultStatus.Completed, TransactionId = $"pi_last_{_id:N}", Amount = owed };
        var last = await gateway.Payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = _id, ProviderAlias = PaymentLinkTestDriver.Alias, PaymentMethodToken = "tok", Amount = owed, IdempotencyKey = $"last-{_id:N}"
        });
        last.Success.ShouldBe(owed > 0m, $"{story}; {PaymentLinkTestDriver.Text(last)}");
        var status = await gateway.Payments.GetInvoicePaymentStatusDetailsAsync(_id);
        status!.BalanceDue.ShouldBe(0m, story);
    }

    private async Task DoAsync(string step, decimal amount)
    {
        var payments = _fixture.GetService<IPaymentService>();
        var handler = CreateHandler();
        switch (step)
        {
            case "pay":
                var paid = await payments.RecordPaymentAsync(new RecordPaymentParameters
                {
                    InvoiceId = _id, ProviderAlias = "stripe", TransactionId = $"pi_{_id:N}_{_number++}", Amount = amount
                });
                paid.Success.ShouldBeTrue(paid.Messages.FirstOrDefault()?.Message);
                await handler.HandleAsync(new PaymentCreatedNotification(paid.ResultObject!), CancellationToken.None);
                break;
            case "refund":
                var left = amount;
                foreach (var payment in (await LoadAsync()).Payments!.Where(p => p is { PaymentType: PaymentType.Payment, PaymentSuccess: true }).OrderByDescending(p => p.DateCreated))
                {
                    var open = payment.Amount - (await LoadAsync()).Payments!.Where(p => p.ParentPaymentId == payment.Id && p.PaymentSuccess).Sum(p => Math.Abs(p.Amount));
                    var part = Math.Min(open, left);
                    if (part <= 0m)
                    {
                        continue;
                    }

                    var refund = await payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = part, Reason = "Refund" });
                    refund.Success.ShouldBeTrue(refund.Messages.FirstOrDefault()?.Message);
                    _fixture.DbContext.ChangeTracker.Clear();
                    await CreateHandler().HandleAsync(new PaymentRefundedNotification(refund.ResultObject!, refund.ResultObject!), CancellationToken.None);
                    left -= part;
                }

                left.ShouldBe(0m);
                break;
            case "fail" or "made":
                var last = (await LoadAsync()).Payments!.Where(p => p.PaymentType != PaymentType.Payment).MaxBy(p => p.DateCreated)!;
                var source = (await LoadAsync()).Payments!.Single(p => p.Id == last.ParentPaymentId);
                if (step == "fail")
                {
                    (await payments.RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
                    {
                        ProviderAlias = "stripe", RefundTransactionId = last.TransactionId!, OriginalTransactionId = source.TransactionId,
                        InvoiceId = _id, Amount = -last.Amount, WebhookEventId = $"evt_{_number++}"
                    })).Success.ShouldBeTrue();
                    _fixture.DbContext.ChangeTracker.Clear();
                    var failed = (await LoadAsync()).Payments!.Single(p => p.Id == last.Id);
                    failed.PaymentSuccess.ShouldBeFalse();
                    await handler.HandleAsync(new PaymentRefundFailedNotification(failed, null), CancellationToken.None);
                }
                else
                {
                    var made = await payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
                    {
                        ProviderAlias = "stripe", RefundTransactionId = last.TransactionId!, OriginalTransactionId = source.TransactionId,
                        InvoiceId = _id, Amount = -last.Amount, CurrencyCode = "GBP", WebhookEventId = $"evt_{_number++}"
                    });
                    made.ResultObject.ShouldNotBeNull().PaymentSuccess.ShouldBeTrue();
                    _fixture.DbContext.ChangeTracker.Clear();
                    await handler.HandleAsync(new PaymentRefundedNotification(made.ResultObject!, made.ResultObject!), CancellationToken.None);
                }

                break;
            case "old":
                await ChangeAsync(db =>
                {
                    foreach (var refund in db.Payments.Where(p => p.InvoiceId == _id && p.PaymentType != PaymentType.Payment))
                    {
                        refund.AuthorizedAmount = null;
                    }
                });
                break;
            case "credit":
                var credit = new Return
                {
                    InvoiceId = _id, CustomerId = _customer, RmaNumber = $"RMA-{Guid.NewGuid():N}"[..20], Status = ReturnStatus.Completed,
                    ReturnType = ReturnType.StoreCredit, CurrencyCode = "GBP", RefundAmount = amount, RefundAmountInStoreCurrency = amount,
                    GiftCardId = Guid.NewGuid(), DateRequested = DateTime.UtcNow, DateCompleted = DateTime.UtcNow
                };
                StoreCreditTaxReturn.Mark(credit);
                await ChangeAsync(db => db.Returns.Add(credit));
                await handler.HandleAsync(new ReturnRefundedNotification(credit, amount, giftCard: new GiftCard()), CancellationToken.None);
                break;
            case "lost" or "won":
                foreach (var payment in (await LoadAsync()).Payments!.Where(p => p is { PaymentType: PaymentType.Payment, PaymentSuccess: true }))
                {
                    (await payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
                    {
                        ProviderAlias = "stripe", DisputeId = $"dp_{payment.Id:N}", OriginalTransactionId = payment.TransactionId, InvoiceId = _id,
                        IsResolved = true, Outcome = step, CurrencyCode = "GBP", OccurredAtUtc = DateTime.UtcNow
                    })).Success.ShouldBeTrue();
                    _fixture.DbContext.ChangeTracker.Clear();
                }

                // Staff release the order
                await ChangeAsync(db =>
                {
                    foreach (var order in db.Orders.Where(o => o.InvoiceId == _id))
                    {
                        order.Status = OrderStatus.Pending;
                    }
                });
                break;
            case "units":
                var request = new EditInvoiceDto { EditReason = "Units", LineItems = [new EditLineItemDto { Id = _line, Quantity = (int)amount }] };
                var preview = await _fixture.GetService<IInvoiceEditService>().PreviewInvoiceEditAsync(_id, request);
                var edit = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
                {
                    InvoiceId = _id, AuthorId = null, AuthorName = "Staff", Request = request
                });
                edit.Success.ShouldBeTrue(edit.ErrorMessage);
                preview.ShouldNotBeNull().BalanceDue.ShouldBe((await payments.GetInvoicePaymentStatusDetailsAsync(_id))!.BalanceDue, "preview");
                // The provider of this shop is not asked by the edit service of the fixture, which then forgets it
                await ChangeAsync(db => SetProvider(db.Invoices.Single(i => i.Id == _id)));
                await handler.HandleAsync(new InvoiceAggregateChangedNotification(await LoadAsync(), AggregateChangeType.Updated, AggregateChangeSource.Invoice), CancellationToken.None);
                break;
            default:
                throw new ArgumentException(step);
        }

        _fixture.DbContext.ChangeTracker.Clear();
    }

    private sealed record State(
        decimal Total, decimal Paid, decimal Refunded, decimal Credited, decimal ChargedBack, decimal BalanceDue, decimal Shown, decimal Statement,
        decimal TaxReport, decimal Breakdown, decimal Provider, bool IsForStaff);

    private async Task<State> ReadAsync()
    {
        var invoice = await LoadAsync();
        var status = (await _fixture.GetService<IPaymentService>().GetInvoicePaymentStatusDetailsAsync(_id))!;
        var (label, _, row) = Core.Payments.Services.InvoiceBalanceRule.Describe(invoice, status);
        var shown = row == "Credit Due" ? -status.CreditDue : row == "Balance Due" ? status.BalanceDue : 0m;
        label.ShouldNotBeNull();
        var (from, to) = (DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddDays(3));
        using var scope = _fixture.CreateScope();
        var statement = await ActivatorUtilities.CreateInstance<StatementService>(scope.ServiceProvider).GetStatementDataAsync(
            new GenerateStatementParameters { CustomerId = _customer, PeriodStart = from, PeriodEnd = to });
        var tax = await _fixture.GetService<IFinancialReportingService>().GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = from, EndDate = to });
        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(from, to);
        _reportTax = tax.TotalTaxCollected;
        await using var db = _fixture.CreateDbContext();
        var credited = (await db.Returns.AsNoTracking().Where(r => r.InvoiceId == _id).Select(r => r.RefundAmount).ToListAsync()).Sum();
        return new State(
            invoice.Total, status.TotalPaid, status.TotalRefunded, credited, status.TotalChargedBack, status.BalanceDue, shown, statement.ClosingBalance,
            tax.TotalNetSales + tax.TotalTaxCollected, sales.TotalSales, _provider.Net,
            invoice.ExtendedData.ContainsKey(TaxLifecycleExtendedDataKeys.ReconciliationRequired));
    }

    private async Task SeedAsync()
    {
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _provider.Reset();
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("accounts@example.com");
        var invoice = builder.CreateInvoice(total: 180m, customer: customer);
        invoice.SubTotal = invoice.AdjustedSubTotal = 150m;
        invoice.Tax = 30m;
        invoice.CurrencyCode = invoice.StoreCurrencyCode = "GBP";
        SetProvider(invoice);
        var order = builder.CreateOrder(invoice, builder.CreateWarehouse(), status: OrderStatus.Pending);
        order.ShippingCost = 0m;
        var line = builder.CreateLineItem(order, name: "Product", quantity: 3, amount: 50m, taxRate: 20m);
        await builder.SaveChangesAsync();
        (_id, _customer, _line) = (invoice.Id, customer.Id, line.Id);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private static void SetProvider(Invoice invoice) => invoice.ExtendedData = new Dictionary<string, object>(invoice.ExtendedData)
    {
        [Constants.ExtendedDataKeys.TaxProviderAlias] = "ledger",
        [Constants.ExtendedDataKeys.TaxProviderTransactionId] = "INV-1"
    };

    private TaxTransactionLifecycleHandler CreateHandler() => new(
        _fixture.GetService<IInvoiceService>(), _fixture.GetService<IPaymentService>(), _providers.Object,
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), _fixture.GetService<ICurrencyService>(),
        NullLogger<TaxTransactionLifecycleHandler>.Instance);

    private async Task ChangeAsync(Action<MerchelloDbContext> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(db);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == _id);
    }
}
