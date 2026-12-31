using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Accounting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>Any order of steps, against a calculation of its own of what is due.</summary>
public partial class RefundThenEditMoneyTests
{
    /// <summary>What is due, kept by hand from the steps alone.</summary>
    private sealed class OwnDue
    {
        public decimal Total = 180m, Paid;
        public readonly List<(decimal Amount, decimal Free)> Refunds = [];
        public bool IsOld;
        public (decimal Amount, decimal Free)? Failed;
        private decimal Refunded => Refunds.Sum(r => r.Amount);
        private decimal Open => Total - Paid + Refunded;
        private decimal Free => Math.Min(Math.Max(0m, Open), IsOld ? Paid >= Total ? Refunded : 0m : Refunds.Sum(r => r.Free));
        public decimal Due => Refunded > 0m && Paid - Refunded <= 0m ? 0m : Open - Free;
        private decimal RealDue => Open - Free;

        public void Pay(decimal amount) => Paid += amount;

        public void Refund(decimal amount)
        {
            Settle(Free);
            var (isDue, freeBefore) = (RealDue > 0m, Free);
            Refunds.Add((amount, 0m));
            Refunds[^1] = (amount, isDue ? 0m : Math.Max(0m, Open - freeBefore));
        }

        public void Edit(decimal total)
        {
            Settle(Free);
            Total = total;
            Settle(Free);
        }

        public void Fail()
        {
            Failed = Refunds[^1];
            Refunds.RemoveAt(Refunds.Count - 1);
        }

        public void Made()
        {
            Refunds.Add(Failed!.Value);
            Failed = null;
        }

        /// <summary>The newest refunds keep their part, what was paid once more was for the oldest.</summary>
        private void Settle(decimal left)
        {
            for (var i = Refunds.Count - 1; i >= 0; i--)
            {
                var part = Math.Min(left, IsOld ? Refunds[i].Amount : Refunds[i].Free);
                Refunds[i] = (Refunds[i].Amount, part);
                left -= part;
            }

            IsOld = false;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task AnyOrderOfSteps_EveryScreenAsksWhatIsDue(int block)
    {
        var wrong = new List<string>();
        var (checks, asking, afterRefund, fails, providers) = (0, 0, 0, 0, 0);
        for (var seed = block * 7000; seed < (block * 7000) + 25; seed++)
        {
            var random = new Random(seed);
            await SeedAsync();
            var own = new OwnDue();
            var steps = new StringBuilder($"[{seed}]");
            var (isLost, isFailed, wasOld, wasDisputed, isLastFailed) = (false, false, false, false, false);
            for (var i = 0; i < 9; i++)
            {
                var net = own.Paid - own.Refunds.Sum(r => r.Amount);
                var (step, amount) = random.Next(18) switch
                {
                    _ when isLost => ("won", 0m),
                    _ when i == 0 && seed % 3 != 0 => ("pay", 180m),
                    _ when i == 1 && seed % 3 == 1 => ("refund", 10m * random.Next(1, 7)),
                    0 or 1 or 2 => ("units", (decimal)random.Next(1, 6)),
                    3 or 4 or 5 when own.Total > net => ("pay", random.Next(3) == 0 ? 20m : own.Total - net),
                    6 or 7 or 8 or 16 or 17 when net > 0m => ("refund", Math.Min(net, 10m * random.Next(1, 7))),
                    9 when net > 0m => ("lost", 0m),
                    10 or 11 or 14 or 15 when !wasDisputed && own.Failed == null && own.Refunds.Count > 0 && own.Refunds[^1].Amount > 0m => ("fail", 0m),
                    12 when own.Failed != null && isLastFailed => ("made", 0m),
                    13 when own.Refunds.Count > 0 && own.Failed == null && i > 1 => ("old", 0m),
                    _ => ("none", 0m)
                };
                if (step == "none" || (step == "refund" && own.Failed != null))
                {
                    continue;
                }

                steps.Append($" {step} {amount:0},");
                try
                {
                    await DoAsync(step, amount);
                }
                catch (Exception ex)
                {
                    wrong.Add($"{steps} THREW {ex.Message.Replace('\n', ' ')}");
                    break;
                }

                switch (step)
                {
                    case "units": own.Edit(60m * amount); break;
                    case "pay": own.Pay(amount); break;
                    case "refund":
                        // The driver of the test divides a refund over the payments, the newest first
                        var rows = (await LoadAsync()).Payments!.Where(p => p.PaymentType != PaymentType.Payment && p.PaymentSuccess).OrderBy(p => p.DateCreated).ToList();
                        var made = rows.Skip(own.Refunds.Count).Select(p => -p.Amount).ToList();
                        made.Sum().ShouldBe(amount);
                        made.ForEach(own.Refund);
                        break;
                    case "fail": own.Fail(); (isFailed, fails) = (true, fails + 1); break;
                    case "made": own.Made(); break;
                    case "old": (own.IsOld, wasOld) = (true, true); break;
                    case "lost": (isLost, wasDisputed) = (true, true); break;
                    case "won": isLost = false; break;
                }

                isLastFailed = step == "fail" || (isLastFailed && step is "units" or "pay" && own.Failed != null);
                var state = await ReadAsync();
                var due = isLost ? 0m : own.Due;
                checks++;
                asking += due > 0m ? 1 : 0;
                afterRefund += due > 0m && own.Refunds.Count > 0 ? 1 : 0;
                var problem = await FindDifferenceAsync(state, due, isLost);
                if (problem != null)
                {
                    wrong.Add($"{steps} due {due}: {problem}; {state}");
                    break;
                }

                // The provider ends at what the shop keeps; after a failed refund it may be lower by the return that it already has
                var excess = Math.Max(0m, state.Paid - state.Total);
                var kept = state.Total - Math.Max(0m, state.Refunded - excess);
                if (!isLost && due == 0m && state.Paid >= state.Total && !state.IsForStaff)
                {
                    providers++;
                    if (isFailed ? state.Provider > kept : state.Provider != kept)
                    {
                        wrong.Add($"{steps} PROVIDER {state.Provider}, kept {kept}, old {wasOld}; {string.Join("; ", _provider.Calls)}");
                        break;
                    }
                }
            }

            _output.WriteLine(steps.ToString());

            // An order whose money all went back stays refunded: nobody asks, and no payment is taken
            if (!isLost && wrong.Count == 0 && own.Paid > own.Refunds.Sum(r => r.Amount))
            {
                await ForgetRemindersAsync();
                await ShouldAskForAsync(Math.Max(0m, own.Due), steps.ToString());
            }
        }

        _output.WriteLine($"compared {checks} steps, {asking} with money due, {afterRefund} of them after a refund, {fails} failed refunds, {providers} at the provider");
        wrong.ShouldBeEmpty();
        afterRefund.ShouldBeGreaterThan(3);
        fails.ShouldBeGreaterThan(2);
    }

    private Task ForgetRemindersAsync() =>
        ChangeAsync(db =>
        {
            var invoice = db.Invoices.Single(i => i.Id == _id);
            invoice.ExtendedData = invoice.ExtendedData.Where(e => !e.Key.Contains("Reminder", StringComparison.OrdinalIgnoreCase)).ToDictionary(e => e.Key, e => e.Value);
        });

    private async Task<string?> FindDifferenceAsync(State state, decimal due, bool isLost)
    {
        var asked = Math.Max(0m, due);
        if (state.Shown != due || state.Statement != due)
        {
            return $"order page {state.Shown}, statement {state.Statement}";
        }

        await ChangeAsync(db => db.Invoices.Single(i => i.Id == _id).DueDate = DateTime.UtcNow.AddDays(-3));
        using var scope = _fixture.CreateScope();
        var statements = ActivatorUtilities.CreateInstance<StatementService>(scope.ServiceProvider);
        var list = (await statements.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters { AccountCustomersOnly = false })).Items.Sum(i => i.BalanceDue);
        var total = (await statements.GetOutstandingBalanceAsync(_customer)).TotalOutstanding;
        var dashboard = (await _fixture.GetService<IReportingService>().GetOrderStatsAsync()).TotalOutstandingValue;
        var reminders = 0;
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<InvoiceOverdueNotification>(), It.IsAny<CancellationToken>()))
            .Callback(() => reminders++).Returns(Task.CompletedTask);
        await ForgetRemindersAsync();
        await new InvoiceReminderService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), _fixture.GetService<IPaymentService>(), publisher.Object,
            NullLogger<InvoiceReminderService>.Instance).ProcessRemindersAsync(new InvoiceReminderSettings());
        var details = await _fixture.GetService<IPaymentService>().GetInvoicePaymentStatusDetailsAsync(_id);
        var invoiceNow = await LoadAsync();
        var isSent = PaymentForDelivery.IsSettled(details, invoiceNow.Orders!.Single(), invoiceNow.Total);
        var mayBeSent = !isLost && asked == 0m && details!.Status is not (InvoicePaymentStatus.Refunded or InvoicePaymentStatus.Unpaid);
        return (list, total, dashboard, reminders > 0, isSent) == (asked, asked, asked, asked > 0m, mayBeSent)
            ? null
            : $"list {list}, customer {total}, dashboard {dashboard}, reminders {reminders}, sent {isSent} ({details!.Status})";
    }

    /// <summary>The same report of a failed refund twice: the provider hears of the item once.</summary>
    [Theory]
    [InlineData("pay 180, units 2, refund 60, units 3, fail", 180)]
    [InlineData("pay 180, refund 60, fail", 120)]
    [InlineData("pay 180, refund 60, units 2, fail", 120)]
    public async Task FailedRefundToldTwice_IsBookedOnce(string steps, decimal provider)
    {
        await SeedAsync();
        foreach (var step in steps.Split(", "))
        {
            await DoAsync(step.Split(' ')[0], step.Contains(' ') ? decimal.Parse(step.Split(' ')[1]) : 0m);
        }

        var calls = _provider.Calls.ToList();
        var failed = (await LoadAsync()).Payments!.Single(p => p.PaymentType != PaymentType.Payment);
        await CreateHandler().HandleAsync(new PaymentRefundFailedNotification(failed, null), CancellationToken.None);
        await CreateHandler().HandleAsync(new PaymentRefundFailedNotification(failed, null), CancellationToken.None);
        _output.WriteLine(string.Join("; ", _provider.Calls));
        _provider.Calls.ShouldBe(calls);
        _provider.Net.ShouldBe(provider);
    }

    /// <summary>A gateway divided a refund of 60, and 20 of it fails after a unit was added.</summary>
    [Fact]
    public async Task PartOfADividedRefundFails_OnlyTheUnitIsDue()
    {
        await SeedAsync();
        await DoAsync("pay", 180m);
        await DoAsync("refund", 60m);
        await ChangeAsync(db => db.Payments.Single(p => p.InvoiceId == _id && p.PaymentType != PaymentType.Payment).TransactionId = "re_a,re_b");
        await DoAsync("units", 4m);
        (await ReadAsync()).BalanceDue.ShouldBe(60m);
        var source = (await LoadAsync()).Payments!.Single(p => p.PaymentType == PaymentType.Payment);
        await _fixture.GetService<IPaymentService>().RecordWebhookRefundFailureAsync(new RecordWebhookRefundFailureParameters
        {
            ProviderAlias = "stripe", RefundTransactionId = "re_b", OriginalTransactionId = source.TransactionId, InvoiceId = _id, Amount = 20m, WebhookEventId = "evt_part"
        });
        _fixture.DbContext.ChangeTracker.Clear();
        var state = await ReadAsync();
        (state.Refunded, state.BalanceDue).ShouldBe((40m, 60m));

        // The gateway makes that part after all
        var made = await _fixture.GetService<IPaymentService>().RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe", RefundTransactionId = "re_b", OriginalTransactionId = source.TransactionId, InvoiceId = _id, Amount = 20m,
            CurrencyCode = "GBP", WebhookEventId = "evt_made"
        });
        made.ResultObject.ShouldNotBeNull().PaymentSuccess.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        state = await ReadAsync();
        (state.Refunded, state.BalanceDue).ShouldBe((60m, 60m));
    }
}
